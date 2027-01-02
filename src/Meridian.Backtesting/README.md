---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-BACKTESTING
path: src/Meridian.Backtesting
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-21
---

# src/Meridian.Backtesting

Strategy Builder protects the first read through evidence publication with a shared reader
lease. Its membership index detects lost records across restarts. Keep the Builder research
directory and its independent lifecycle index together when restoring the data root.

### Retained-run portfolio study: empirical interval tail

The Strategy portfolio study reports the empirical fifth percentile of unadjusted combined value
changes `(current - previous) / previous` on adjacent dates in its shared grid. Each run must have
its own retained value and the study's common reporting currency at both endpoints, and the previous
combined value must be positive; carried endpoints, unknown or inconsistent currencies and nonfinite
results are excluded. No currency conversion is applied. The response gives valid and excluded
interval counts, currency-excluded intervals and minimum/maximum calendar-day lengths. Intervals can be irregular. Allocated
runs use the study's proportional scaling; cash flows are not adjusted. The signed result can be
positive. It is not a daily or annualized return, VaR, forecast, statistical guarantee, or trading
or risk control. Fewer than 20 valid intervals is unavailable; 20–99 is small-sample; 100 or more
is measured, not proof of reliability. An unstudied portfolio has no tail result.

The calculation uses the centrally pinned unmodified Math.NET Numerics 5.0.0
`ArrayStatistics.QuantileCustomInplace` with `QuantileDefinition.R1` (inverse empirical CDF),
on a copied array. The reviewed upstream version is commit
`4435308e1b0efcb40dc483140059a4e3a2204044`. Its MIT notice is included from
[`Meridian.Optimization/THIRD-PARTY-NOTICES.MathNet.txt`](../Meridian.Optimization/THIRD-PARTY-NOTICES.MathNet.txt)
in Backtesting output and packages; distributors must retain it. Existing portfolio calculations
can still overflow on extreme decimal inputs before the tail calculation is reached.

When retaining backtest journals, use a fresh scope for each batch or walk-forward invocation.
Batch variants append `/batch/<zero-based index>`. Walk-forward windows append
`/walk-forward-training/<window index>` for the training batch and
`/walk-forward-test/<window index>` for the out-of-sample run. Each child writes its own journal.

The runs of one study share one reading of the stored daily bars (`StudyReplayInputs`), so every run
sees the bars as the study first read them, and the next study reads the files again. Folders that
also hold ticks, and studies over 500,000 bars, are read by each run. Create one instance per study
and never keep it longer. The built-in preflight retains the last archive coverage index within that
study for the same absolute root, dates, normalized symbol sequence and parsing culture. Coverage
warnings reflect that snapshot until a new study or incompatible request. Security Master and
instrument validation still run each time. Order-book runs rescan live Level 2 coverage. Sealed runs
bypass this index and still verify the stored files themselves.

Canonical cash-dividend entitlement receipts retain versioned position evidence, the native unit
and lot multiplier, and the ledger functional currency. Declaration and cash settlement leave
position quantity and carrying basis unchanged; the entitlement remains fixed through later sales.

Simulated security buys, disposals, short sales/covers, return of capital and fractional
corporate-action settlements retain producer-supplied investing cash-flow attribution when
their journals are first posted. Reported cash flows therefore use the actual cash movement;
carrying-basis relief and realized gain/loss do not become separate operating cash flows.

With short selling disabled, `SimulatedPortfolio` rejects any sell that would leave the position net short, including a sell larger than the current long (long 100, sell 150); it previously rejected only sells from a flat or short position.

A refused fill throws `FillRejectedException` before any portfolio state changes (short selling
or margin not permitted, or a fill canonical raw-price replay cannot represent, such as a short).
The engine and delisting monitor discard only those fills and continue the run. Any other failure
while applying a fill may leave the portfolio partly updated, so it ends the run instead.

An annualised return too large for `decimal` (a 25% one-day gain compounds past it) is reported capped at 1e12 instead of aborting the metrics build. Walk-forward stitched out-of-sample total and annualised returns use the same cap.

Before posting a multi-slice all-or-none or fill-or-kill order, the engine checks the
whole proposed sequence against the account. Each slice uses its own price and
commission. A later refusal for insufficient cash, unsettled proceeds, a short sale
or an exhausted nominated lot leaves every slice unbooked. Partial orders retain
only the accepted quantity and charges. A rejected slice cannot consume the
commission minimum for a later one.

XIRR is computed from investor-boundary flows only (initial capital out, terminal equity in); internal trade, commission and dividend flows are already inside equity. A loss of 100% or more reports an annualised return of -100% instead of aborting the metrics build.

`BacktestRequest.BenchmarkSymbol` is optional. When it is set, the engine reads that symbol's daily
bars through the replay's own stream builder: the same data root and `BarSources` filter. A run
bound to a research working set reads only the benchmark partitions that the set sealed. The
benchmark's price treatment (`BenchmarkRelativeMetrics.PriceTreatment`) follows the run's own
corporate-action mode. A run that back-adjusts through an adjustment service gets service-adjusted
benchmark bars (`AdjustedBars`). A run that accounts for actions through positions (stored,
populated or explicit asset events, or canonical events) reads raw benchmark bars and restates them
with the same split and distribution events, looked up from the same source when the benchmark is
outside the universe (`RawWithRunActions`). Distributions are reinvested at the ex-date close, so
the benchmark return is a total return like the strategy's equity. A run that applies no actions
compares raw closes (`RawPriceOnly`). The benchmark bars then go through `UnexplainedSplitDetector`.
A split-sized overnight move that no applied action explains makes the metrics `Unavailable`, as
does an action with no stated price effect (a merger or spin-off), so a split is never measured as
a benchmark loss. The benchmark is not traded or added to the universe,
and the read is not counted in the run's input coverage. `BenchmarkRelativeMetricsCalculator`
aligns the benchmark closes with day-end equity on common dates and passes the paired simple
returns to the F# `PerformanceSeries`. That gives beta, Jensen's alpha against the scalar
`RiskFreeRate` (252 periods a year), correlation, tracking error, information ratio, active
return, and the benchmark's total return and maximum drawdown. When the request has a
`RiskFreeRateSeries`, alpha uses each return date's series rate (the scalar where the series has
none), the hurdle Sharpe and Sortino use. Results go to
`BacktestMetrics.BenchmarkRelative`. If there are no benchmark bars, fewer than 20 aligned
observations, the working set refuses the read, the bars mix price bases, or equity reaches zero,
the status is `Unavailable` with a reason and no numbers are reported. An unset benchmark leaves
metrics, the serialized request and the realism descriptor unchanged. A named benchmark is part of
`ExecutionRealismDescriptor.BenchmarkSymbol`, so two runs that differ only in benchmark have
different run identities. Backtest Studio passes
`BacktestStudioRunRequest.BenchmarkSymbol` to the native engine when the native request has no
benchmark of its own. The Strategy Builder backtest (`StrategyBuilderBacktestRequest.BenchmarkSymbol`,
both the in-memory and the counted trial route) passes a validated symbol to the engine and returns
`StrategyBuilderBacktestResponse.Benchmark`; its rules-off baseline is run without one, and the trial
key ignores it, since a benchmark changes no fill or trade. No study, scan or evidence record reports a
benchmark, so each one refuses a malformed benchmark with the single backtest's message and otherwise
removes it before running (`StrategyBuilderBacktestService.ForStudy`): none of their runs reads the
benchmark's bars, and a kept sweep's assumptions name none. The source comparison returns each source
run's equity curve (`StrategyBuilderProviderRun.Equity`, at most
`StrategyBuilderResearchService.MaxProviderEquityPoints`, sampled evenly) and, on each one-sided trade,
both sources' closes for that day (`StrategyBuilderProviderEntryDifference.Closes`).

`MarketImpactFillModel` leaves an order working on a zero-volume bar (no traded liquidity) and caps
square-root impact at `MaxImpactFraction` (50%), so a thin bar can no longer drive a sell fill price
to zero or below.

Reducing an OCO sibling after the other leg fills keeps the sibling's own filled shares in its
total `Quantity`, so a partly filled bracket exit keeps working the full remaining position instead
of losing the already-filled amount a second time.

## Holdings loss study

`HoldingsRisk/HoldingsLossStudyService.cs` replays stored daily moves on current holdings for
`POST /api/portfolio/loss-study`. The host passes in the authorized book at the marks the portfolio
page shows; the service reads bars through `StrategyBuilderDiscoveryService` and uses
`PortfolioRisk.TailContributions` and `Diversification` for the arithmetic. One calendar serves every
holding: dates more than half of them have a close for. A holding needs closes on 90% of the window,
and a move counts only when every included holding has both closes. Tried trades never shape the window. A holding that fails is left out
by name. It retains nothing, and no risk control reads it. See the
[operator guide](../../docs/operators/holdings-loss-study.md).

The daily distribution uses the same signed changes and common sessions as the chart.
The [statistical method](../../docs/engineering/distribution-analytics.md) also documents the
separate synthetic model comparator in `Research/LossModelComparison.cs`.

## Holdings scenario

`HoldingsRisk/HoldingsScenarioService.cs` reprices the same authorized book under hypothetical prices,
volatility, rates and time for `POST /api/portfolio/scenario`. It decides what may be priced and names
what may not; `HoldingScenarios` in `Meridian.FSharp` does the arithmetic. Each option starts from the
volatility that returns its own mark, so the baseline is the value the portfolio page shows. A share's
mark also prices the options on it. No risk control reads it. See the
[operator guide](../../docs/operators/holdings-scenario.md).

Every evaluation reads through `ScenarioInputs`, which remembers each mark and reference it returned.
`HoldingsScenarioRecordService` keeps a result with that `HoldingsScenarioBaseline` in
`risk/holdings-scenarios/<account or whole-book>/`, write once, through the store margin stress runs use
(`WriteOnceJsonStore` in `Meridian.Storage`). `HoldingsScenarioService.Since.cs` reruns a kept baseline and
explains the difference from today's book. `HoldingsScenarioService.Choices.cs` puts several sets of trades
through the same conditions, on either. To change the arithmetic, raise `ModelVersion`: kept results are
never recalculated in place, and the comparison reports when today's model disagrees with one.

## Holdings period replay

`HoldingsRisk/HoldingsPeriodReplayService.cs` carries the same book through a past period's stored closes
for `POST /api/portfolio/period-replay`, or finds the stretch that would have cost it the most. It shares
`HoldingPricing` with the scenario (what may be repriced, and from which volatility) and `StoredCloses`
with the loss study (sources, price bases and the shared calendar), so all three leave out the same
holdings for the same reasons. Moves are always measured from the period's first close. An option that
expires on the way keeps its exercise value. A stand-in is used only when the caller names one. No risk
control reads it. See the [operator guide](../../docs/operators/holdings-period-replay.md).

A replay reads holdings, identities and closes through `ReplayInputs`. `HoldingsReplayRecordService` keeps a
result with a `HoldingsReplayBaseline`, which holds the closes on the dates replayed and not the history a
search looked through. A comparison with today pins those dates and closes, and reports stored closes that
were corrected since. Kept scenarios and replays share `KeptStudyFiles` (one file per study, by account) and
`HoldingsAttribution` (how a difference is split).

A replay may hold 250,000 closes, so a list never holds more than it must. `KeptStudyFiles.ListAsync` checks and
parses one file, keeps its summary and lets the study go before the next. `KeptStudyListing` limits this host to
two such files at a time, whatever the account or kind, so lists that run together wait for each other. A summary
must not refer to the result, path, holdings or baseline. A file over 64 MiB is counted as unreadable. See the
[measurements](../../benchmarks/results/kept-study-listing-2026-12-26/README.md).

## Source-sensitive research

Before selecting a universe, check the [discovery workflow](../../docs/engineering/strategy-builder-discovery.md)
for monitor failures and replay coverage. Preserve the ticker alongside identity, check
revisions and include the requested warm-up when assessing a frozen population.

`StrategyBuilderResearchService.ProviderSensitivityAsync` compares actual source-restricted
replays. `StrategyBuilderProviderImpact` separates equity and simulated fills from terminal
agreement. Both the response and revision-bound advisory review use those measurements.
For each pair, the engine can retain the earliest disputed and one-sided closes, a
one-sided rule entry and a differing exit. The two prices travel as decimal strings.
Older records can lack these examples. Never reconstruct them from current bars.
See the [study methodology and upgrade notes](../../docs/engineering/strategy-builder-research-evidence.md#investigating-identical-exits-with-different-risk).

## Purpose

Multi-symbol replay compares full UTC ticks and preserves requested-symbol order for equal instants,
including mixed flat and per-symbol storage layouts. Stream initialization and cancellation attempt
disposal of every opened enumerator. When initialization and disposal both fail, the aggregate
preserves the initialization error alongside every cleanup error.

Backtesting contains runtime support for historical strategy simulation and replay-oriented research workflows.

## Layer responsibility

This layer should keep simulation behavior isolated from live execution while producing evidence that can flow into research and paper validation.

Security Master dependencies come from `Meridian.Contracts.SecurityMaster`, with no Application
project reference. The engine accepts separate identity and trading-parameter query services;
`CorporateActionAdjustmentService` requires only the resolver and corporate-action query interface
and implements the canonical live-position adjuster. Existing aggregate query callers retain the
identity fallback, while hosts can compose the narrow services independently.
The original aggregate-query constructor remains available with its original CLR signature and
optional arguments for existing compiled callers.

`AddMeridianBacktesting` composes `CorporateActionAdjustmentService` from the corporate-action
query and resolver when no adjustment service is registered, retaining adjusted-price support
across browser, CLI and WPF hosts. Identity and corporate-action queries also enable the broader
automatic portfolio-event source, which serves explicit population too, so both bind the security the
engine does. `SecurityMasterAssetEventSource` remains for hosts that register only a resolver; request policy
selects one population path before replay. An unavailable Security Master remains visible in the run's bias
disclosure.

## Key folders and files

- `Meridian.Backtesting.csproj` - backtesting runtime project boundary.
- [Contractual income research](../../docs/examples/contractual-income/README.md) ranks verified security and loan projections and stresses the selected portfolio through `ContractualIncome/IncomeStrategy.cs`.
- [Embedded-option research](../../docs/examples/embedded-options/README.md) values call, put and prepayment rights and simulates who exercises them on each rate path through `EmbeddedOptions/EmbeddedOptionStrategy.cs`.
- `BacktestStudioContracts.cs` - Backtest Studio request, handle, status, and engine contracts.
- `BacktestStudioRunOrchestrator.cs` - validates and records accepted, terminal, cancelled, and
  failed Studio runs when invoked directly; it is not registered in the workstation host and is
  not the supported W6 operator path.
- `MeridianNativeBacktestStudioEngine.cs` - native Meridian engine adapter that returns canonical
  SDK backtest results.
- `BacktestPreflightService.cs` - backtest-scoped preflight checks for date range, replay-data
  coverage, execution-model compatibility, and optional Security Master validation.
- `Engine/` - `BacktestEngine`, the multi-symbol merge, contingent orders, delisting and universe
  discovery.
- `FillModels/` - bar-midpoint, market-impact and order-book models apply the shared F# rules
  for triggers, execution prices, liquidity and time in force. The engine reconciles only admitted fills, creates child
  identifiers and applies the sibling changes returned by `SimulatedOrderRules`.
- `Portfolio/` - `SimulatedPortfolio` and commission models. One F# fill allocation supplies
  opening and closing quantities to both lot accounting and journal evidence. Reversals
  split fees in proportion to the closed quantity and assign the remainder to the new lot.
- `Metrics/` - `BacktestMetricsEngine`, `BenchmarkRelativeMetricsCalculator`, `XirrCalculator` and post-simulation TCA.
- `StrategyBuilder/` - Strategy Builder backtest, evidence and reference services behind the
  strategy-builder routes.
- `WalkForward/` - `WalkForwardService`. Each training and test window replays
  `WarmupDays` of earlier history to the strategy first (default: `TrainingDays`; `0` starts
  cold), through `BacktestRequest.WarmupFrom` (backtesting-010).
  `EmbargoDays` leaves unused days between training and test; warm-up still replays them.
- `Plugins/` - `StrategyPluginLoader` for strategy plugins.
- `Portfolio/BrokerFees/` - broker commission schedules ported from QuantConnect LEAN (Apache-2.0,
  modified; provenance in each file header) behind `IBrokerFeeSchedule`, plus
  `BrokerFeeScheduleCommissionModel` for single-currency cash equities.
- `Interop/` - engine-neutral `EngineScenario`, normalized `EngineRunResult`, the independent
  `ReferenceScenarioCalculator`, `CrossEngineReconciler`, `EngineRunManifest`,
  `NativeScenarioRunner` and the isolated `NautilusWorkerClient` (worker in
  `tools/interop/nautilus_worker.py`). Market and good-til-cancelled limit,
  stop-market and stop-limit orders are supported; each run declares its bar-level
  `LimitFillConventions` / `StopFillConventions` values, which include LEAN's `EquityFillModel`
  limit and stop rules ported in `LeanEquityLimitFillRule.cs` and `LeanEquityStopFillRule.cs`
  (Apache-2.0, modified). `BarLiquidityConventions` names how much of a market order a bar absorbs
  (native participation cap, NautilusTrader's last-print rule) so volume effects are declared and
  attributed rather than unexplained. Limit and stop-market orders may be day orders and limit
  orders immediate-or-cancel; `TimeInForceConventions` names how each engine reads them, including
  LEAN's `DayTimeInForce` expiry ported in `LeanDayTimeInForceRule.cs` (Apache-2.0, modified).
  Results are simulation observations and never post to the ledger. See
  `docs/integrations/external-engine-interop.md`.

## Important workflows

Native streaming observations are released at the later of source time and receipt time. Late
revisions update the current eligible mark once without replaying earlier decisions or fills.
A withdrawn quote or cancelled last print removes the associated strategy mark and input evidence.
A run tied to a working set can read only the partitions verified before strategy initialization.
A non-executable bar update cannot consume the next execution opportunity for a Day order.
Only admitted windows contribute to replay session coverage. An early correction cannot backdate
a price to a time before receipt of the original print.

`BacktestEngine` notifies `IBacktestOrderTerminationObserver` when filled, cancelled, expired or
rejected pending orders are retired, allowing the shared strategy to release pending intent.
See the [shared SMA contract](../Meridian.Backtesting.Sdk/README.md#shared-sma-decision-contract).

`SecurityTradePostingProjector` supplies the shared long/short trade and commission line
projection from the simulator's exact lot facts. The simulator attaches investing attribution
before posting each projected trade; commissions retain their separate operating cash flow.
Lot selection, corporate-action basis relief and day-end integrity comparisons remain simulation
responsibilities, without reconstructing carrying value from rounded quotes or realized P&L.

The native engine resolves lot denomination from each available Security Master definition
before replay. Fund definitions retain `Units` and equities retain `Shares`, both with multiplier
1. Bond definitions carry `FaceValue` lots with multiplier 1: quantity is face and prices stay a
percentage of par, so cash, market value and P&L divide by 100 once (100,000 face at 101.25 moves
$101,250). Backtests do not model accrued interest. Definitions requiring notional, commitment,
currency, or contract pricing, or a face multiplier other than 1, are refused until a compatible
pricing model exists; replay cannot silently apply equity calculations to them. That rule lives in
`Meridian.Contracts.Backtesting.BacktestInstrumentSupport`; change it there, so preflight, the
Strategy Builder and the support reports (`BacktestInstrumentSupportService`) keep describing what the
engine runs. Legacy runs without a resolved security definition explicitly retain the symbol-only
equity assumption. That applies only when no security is known to have owned the ticker and none that was ever
recorded with it is anything but a share or fund (`security-owner-unknown`). When exactly one owned it and was
recorded after the run's last day, the run uses the terms that applied on that day as known now, applies its
stored corporate actions, and discloses `security-terms-recorded-later`. Imports and feeds date a security and
its ticker from the load, so the run then uses the earliest recorded definition (`EarliestRecorded`), also when
the security is only assumed to be the owner because no other was ever recorded with the ticker.
`Meridian.Contracts.SecurityMaster.SecurityReplayTerms` is the one rule; the engine, action
source, preflight, session schedule and Strategy Builder all call it. `RequireTermsRecordedByEnd` refuses
later-recorded terms instead.
A benchmark outside the universe follows the same rule without ending the run: its metrics are `Unavailable` when
a traded symbol would be refused, and also when its ticker is recorded only after the run. Later-recorded terms of
a certain owner are disclosed as `benchmark-terms-recorded-later`.
Discovery refuses a figure whose bars span a change of the ticker's owner; a shorter window after the change
is still calculated. Lot snapshots require explicit units and positive multipliers.

Long sales and short covers use Ledger's `LotBasisRelief` allocator over the shared decimal
consumption walk. Composite lots supply their exact retained component basis; full closure never
reconstructs that basis from a rounded entry quote. FIFO/LIFO/HIFO ordering and the simulation's
SpecificId-to-FIFO fallback are preserved. This calculation convergence does not manufacture
canonical SecurityIds or acquisition FX, authorize short posting, or replace retained Ledger lots.

`SimulatedPortfolio` resolves posting accounts through the shared `IChartOfAccounts` and
`StandardChartOfAccounts` role registry, retaining existing account identities and brokerage/symbol
scopes for capital, fills, financing, income, and corporate actions. Fill and commission journal
lines consume the shared `SecurityTradePostingProjector` with each leg's exact relieved basis or
short proceeds; simulation keeps its descriptions, activity types, and fill/order references.
The simulator retains short-payable accounting; it does not migrate historical execution journals
that record short positions as credits to Securities.

Principal-paydown position adjustments consume Instruments `FactorPaydownProjectionService`, reduce
total basis by the projected monetary principal, and then recompute per-unit basis. The historical
adjuster uses scalar compatibility economics: it does not retain the prior lot factor or original
face authority required for canonical pro-rata basis relief and premium/discount realization. This
path is a rebuildable simulation, not governed lot-basis parity or an accounting write path.

The live-position adjuster's additive retained-basis overload accepts the paper lot book's exact
total and returns `AdjustedTotalCostBasis`. Splits retain that total; sequential principal paydowns
subtract projected principal before a display unit quote is derived. The old overload and custom
implementers remain compatible, with the absent exact-total field omitted from JSON. Existing
compatibility merger economics are unchanged; this API is not a governed corporate-action journal.

Corporate-action-adjusted engine runs capture the exact symbol/date-filtered JSONL event window
once per shared storage root, prepare one immutable adjustment plan per symbol from its complete bar
history and one Security Master query snapshot, and execute from that captured window. Every symbol
sharing a source is captured before any of those plans is prepared. Only confirmed (including legacy
confirmed-by-default), non-cancelled actions effective by the end of `BacktestRequest.To` in UTC are eligible.

### Corporate-action information cutoff

For adjusted-price research, set `BacktestRequest.CorporateActions` with
`ApplyStoredCorporateActions = false` or use QuantScript's `WithCorporateActionInformation`.
Fixed cutoffs cannot be combined with raw-price portfolio action accounting.

- `CorporateActionInformation.EndOfPeriodRestated` is the compatibility default. Current revisions
  can restate earlier prices even when a correction was recorded after the period ended.
- `new CorporateActionInformation(cutoff)` selects revisions recorded through that instant inclusive,
  before resolving supersession and cancellation. A missing timestamp or incomplete visible chain
  fails the run. The same cutoff applies to every bar in the window.

Only a cutoff reads record times, through
`ISecurityCorporateActionsQueryService.GetCorporateActionRevisionsAsync`. The ordinary
corporate-action query leaves `CorporateActionDto.RecordedAtUtc` unset, so the serialized and
hashed form of stored actions and the `EndOfPeriodRestated` plan version stay as they were.

Compare `BacktestResult.CorporateActionPlans` by ticker and decisions by original action ID.
With unchanged market data, identifier resolution and economic window, replaying the same cutoff
must reproduce the decisions, plan version and adjusted bars. Advance the cutoff to see which
revision superseded the earlier terms, when it was recorded and why the adjustment changed.
For a $200 pre-split bar, correcting a 2-for-1 split to 4-for-1 changes $100 to $50.
Cancellation instead restores $200. Bars on or after the ex-date stay unchanged.

This requires stable, completed Security Master history. PostgreSQL assigns
`corporate_actions.recorded_at` at transaction start. It cannot establish commit visibility,
provider publication time or when a trader learned the news. Daily knowledge reconstruction
remains deferred. Both modes can expose earlier sessions to later information. The cutoff covers
Security Master bar adjustments only. Caller-supplied portfolio events remain explicit inputs.

Historical price adjustments require an explicit `HistoricalPriceBasis.Raw` declaration before
any source close can enter a dividend factor or split calculation. Active plans reject adjusted
and unknown inputs, including legacy `IsAdjusted=false` rows. Output declares `SplitAdjusted`,
`DividendAdjusted`, or `FullyAdjusted` for the complete history, including rows whose adjustment
factor is one. Identity plans preserve the input basis. Captured-plan lookup and content hashes
include precise basis declarations; legacy unknown-basis hash bytes remain unchanged. The existing
missing-prior-close dividend limitation remains a raw, unchanged series rather than an invented
adjusted observation.

Generic research replay requires one consistent historical price basis per effective symbol and
rejects a changed basis before consuming the mixed bar. An Unknown-only series remains available
for generic research, but cannot enter the raw-only accounting or adjustment paths above.

`BacktestRequest.CorporateActionMode` defaults to `Legacy`, preserving the existing automatic stored
action, explicit population, adjusted-price and supplied `AssetEvents` paths and their experiment identities.
Opt-in `RawPricesWithCanonicalEvents` bypasses both mapped-action sources and cannot be combined with
explicit `PopulateAssetEventsFromSecurityMaster`. It captures and validates the entire replay before
strategy initialization: only historical
bars explicitly stamped `PriceBasis=Raw` are accepted. Adjusted, unknown-basis, and non-bar tape
are rejected; this mode bypasses `AdjustForCorporateActions` rather than adjusting prices twice.
It requires active mastered USD equities, fully funded long positions, and canonical cash dividends
and splits. Manual `AssetEvents` are limited to fees. Other action treatments and splits producing
fractional account-level entitlements fail explicitly.
Pending orders crossing a split are refused; v1 does not infer broker order adjustment rules.

Raw-mode dividends freeze held shares before ex-date trading, recognize receivable and income,
and settle the frozen amount on pay date even after the shares are sold. Outstanding receivables
are included in account/portfolio equity and snapshots without becoming spendable cash. Splits
preserve aggregate basis and value; same-day splits precede dividend entitlement, whose terms
are per post-split share. Missing dividend pay dates or non-USD/invalid terms are refused.

`BacktestResult.CanonicalCorporateActions` retains one immutable effective-through action snapshot
and content hash, with canonical source IDs and Security Master versions. Duplicate identical IDs
collapse, conflicting duplicates fail, and amended/cancelled chains use the effective-state fold.
`ToResolvedRealismDescriptor()` includes the snapshot hash for completed experiment identity;
legacy descriptors omit the new fields. All existing positional constructors and deconstruction
shapes are preserved through additive init-only properties. Agreeing economic observations retain
their source IDs in the snapshot and execute only once; conflicting same-date/type terms and multiple
same-day transformations are refused under the existing source policy. The snapshot provides repeatable
source evidence, not transaction-time proof of the announcements known historically. No live or durable accounting
book is posted by this simulation mode.

Native replay counts the historical and aggregate bars it consumes by effective symbol and stamped
source after filtering inputs and deduplicating verified rows. The input coverage retains counts and
verified batch revisions. The resolved realism descriptor includes a stable digest of the source
counts when bars were replayed.

Portfolio asset events fan out to every brokerage account holding the source symbol. Whole-unit
transformations apportion successor shares through exact FIFO entitlements. Fractional entitlements
carry their own basis across lot boundaries, and a combined whole share receives a deterministic
composite lot/fill identity plus immutable component basis provenance. Chained actions scale the
original components instead of collapsing them into the intermediate synthetic lot. Successor notes
retain operator text and replace generated composite summaries with only the current component
lineage; a single-component successor no longer claims the prior composite's contributors. Cash-in-lieu
disposals relieve the remaining fractional securities basis or short payable and recognize the
resulting account-scoped gain or loss in both the ledger and asset-event cash-flow evidence, including
when no successor position remains. Metrics consume the final account snapshots' booked closures
and retained cash-in-lieu disposal evidence. Attribution uses exact relieved basis and account
positions, preserving successor economics and offsetting account positions. Realized symbol
attribution also includes booked per-share corporate-action consideration, income, and fees under
the source symbol; cash-in-lieu principal is excluded while its retained disposal gain is included.
Completed outcomes are
counted per account, symbol, and closing order; partial fills and lot slices of one closing order
remain one outcome, breakeven outcomes count, and each fractional disposal adds one outcome.
Win rate and profit factor deduct the acquisition and closing fees allocated to those disposals.
Acquisition fees follow component entitlements through transformations and stay separate from
securities basis. Older snapshots without retained closures cannot certify trade outcomes; metrics
do not reconstruct missing accounting evidence from fills. External summary imports retain their
own declared coverage instead of invoking this native calculation. A
source-to-destination collision with opposite position directions fails before mutation because it
requires explicit close/cover economics. Short lots preserve explicit direction in position,
account, and aggregate snapshots. Legacy adjustment services that cannot enforce the engine's
effective-through boundary fail closed until they implement prepared plans.

Use this module for strategy backtests, simulation runtime behavior, and backtesting evidence.
Backtest Studio engines must return canonical SDK `BacktestResult` instances so native Meridian and
external engine runs can flow through the same strategy-run repository, comparison, diff, and
portfolio drill-in surfaces.
The supported W6 path is the browser Covered Call form into UI Shared
`CoveredCallBacktestService`, which records a tenant/company-scoped pre-execution entry through the
shared strategy-run repository before queueing the native engine. It requires a stable strategy
identity, at least one operator acceptance requirement, and at least one strict canonical
`evidence://evidence-vault/{vaultId}` reference whose retained manifest resolves inside the
authenticated tenant/company scope. Count, value-length, and aggregate budgets are checked before
Vault I/O. The shared store, replay, run detail, review packet, and Trading readiness path preserve
that scope and evidence lineage.

Covered Call review, shared run comparisons, and new promotion evaluation use the same equity
series. Each point adds the modeled short-call mark and realized P&L to the native day-end
underlying equity, with performance anchored to actual initial capital. Native account positions,
fills, cash flows, and journals retain their underlying-only scope. Provider provenance describes
the current-chain approximation where applicable. A Covered Call result needs a retained modeled
option outcome and a usable performance series for a new promotion assessment. Historical
results and recorded promotion decisions remain readable under their original evidence.

Acceptance text remains a review requirement until the governed Backtest-to-Paper promotion path
records an approved decision with operator, timestamp, audit reference, all four canonical Paper
checklist ids, keyed evidence that exactly matches the source run, and an exact retained Paper child
run in the same scope. Missing, rejected, foreign, or mismatched authority remains review-required
or rejected; a declaration or eligible metric result alone never becomes checklist completion.

`BacktestStudioRunOrchestrator` applies the same contract when called directly and its isolated
tests remain useful contract proof, but no workstation host composes it. The Strategy Designer
endpoint also requires exactly one captured canonical result, while its production compiler
currently captures none, so it fails closed rather than serving as W6 closure evidence. Expanded
strategy formulation and validation are planned under `W13-STRAT-001`, with shared orchestration
tracked by `PRD-106`; the scope decision does not close these implementation or acceptance gaps.
See the [expanded objectives](../../docs/product/history/production-readiness-2026-11-14.md#expanded-strategy-and-order-management-objectives).

### Order cancellation

`IBacktestContext.CancelOrder` and `CancelContingentOrders` stop an order whether it was placed
during the current event or is already working in the engine: a cancelled order cannot fill on a
later event. A cancellation requested while an event is being dispatched does not pre-empt the
fills that same event produces, because the order traded during the bar before the strategy saw
its close; one requested at day end takes effect before the next event. A strategy implementing
`IBacktestOrderTerminationObserver` is told when a cancelled order ends. (Earlier, only orders the engine had not yet picked up were removed, so the unfilled
remainder of a participation-capped order kept trading after the strategy cancelled it.)

### Strategy builder

The [research project contract](../../docs/engineering/plans/research-execution-modernization.md#phase-1-contract)
describes immutable configurations, scoped attempts and reproduction. `ResearchProjectService`
uses saved Builder revisions and the artifact registry. `StrategyBuilderStudyRunService` runs
both walk-forward studies and project attempts under one lease and queue budget. Only a project
attempt enables `ReplayBarFingerprint` to detect corrections in unversioned imports even when
the outcome is unchanged. The digest covers the strategy, warm-up and benchmark bars. See the
[upgrade and recovery notes](../../docs/engineering/plans/research-execution-progress.md#persistence-upgrade-and-rollback)
before restoring a data root.

`StrategyBuilder/` serves strategies described as data (see the Backtesting SDK README for the
definition model) to the workstation:

- `StrategyDefinitionStore` keeps one JSON file per definition under
  `{dataRoot}/strategies/builder/`, partitioned by a hash of tenant and company. A revision is
  the hash of the definition; overwriting or deleting needs the revision the change started
  from, so a concurrent edit is refused rather than lost. Drafts with errors can be saved.
- `StrategyBuilderBacktestService` validates a definition, replays stored daily bars through
  `ComposedStrategy`, and returns a summary, the equity curve, fills, and the journal of
  decisions. Supplying cash events (preferred dividends, for example) runs on unadjusted prices
  so income is not counted twice. A symbol with no stored bars is reported by name.
- Every backtest of a definition with trade rules also runs a baseline: the same definition with
  those rules switched off (base allocation, rebalances and halts kept), over the same window
  with the same costs. The response carries the baseline's summary and equity curve, an
  attribution (net result, baseline result, the rules' contribution, the closed trades' own gain
  or loss, cash-event income and commissions for both), the trade ledger with its statistics,
  and the data-quality report, whose warnings are added to the run's warnings.
- `StrategyBuilderReferenceService` is the builder's use of the Security Master. For each
  instrument it resolves the ticker as of a date and reads identity, asset class and equity
  classification, currency, issuer, venue, identifiers, preferred and convertible terms, tick and
  lot size, dividend schedule, credit rating and confirmed corporate actions. From that it
  produces reference data for the engine, a card per instrument for the UI, and findings: unknown
  or inactive instruments, a non-USD currency, an asset class the engine cannot hold (an error),
  and corporate actions the engine cannot apply. Terms are read as they stand today because the
  Security Master keeps no history for them, and a warning says so. With no Security Master
  configured it degrades to a single warning.
- Corporate actions in a builder backtest come from one of three sources, chosen per request:
  the Security Master's confirmed actions applied to positions and cash on unadjusted prices
  (the default, with any supplied cash events added), supplied cash events only, or back-adjusted
  prices with nothing credited. `requireSecurityMaster` refuses a run with an unknown instrument.
  On unadjusted prices, a run is refused when the engine applied a split or other share-count
  change to an instrument the definition trades: the engine rescales the position, but trade
  rules, rolling series, the trade ledger and dividend fields still read pre-split quantities and
  closes, so a 2:1 split would read as a 50% loss and fire false exits. The refusal names the
  symbol and date; run that window on adjusted prices or choose one that does not span the
  change. A share-count change after the symbol's first replayed warm-up day is refused the same way, and so
  is a warm-up whose stored actions cannot be read. A definition made only of base allocations (no rules, series, rebalances or halts)
  reads none of that state and still runs.
- `StrategyBuilderJsonContext` is the API's wire format: camelCase, enums as strings, unknown
  request properties rejected. The endpoints use it for both directions instead of the host's
  serializer options.
- Every backtest response also carries a signal breakdown: per rule, how many entry signals
  traded and how many each filter turned away. With `includeDailySeries` it adds every series
  value and every instrument close for every trading day, in columns, for charting.
- Every backtest also reports a trade significance check (standard error, t-statistic and a
  seeded bootstrap interval for the average trade return, with a plain verdict and a warning
  under 30 closed trades) and, when `regimeSeries` names a series, closed trades split by whether that series was above zero on
  the day each was entered.
- `StrategyBuilderResearchService` runs studies made of builder backtests, each with the same
  baseline, trade ledger and data checks as a single run:
  - **Sweep** (`/sweep`): every combination of values for the definition's named parameters
    (at most 200), ranked by an objective. The default objective is the rule contribution, the
    net result less the rules-off baseline. The response also carries two pieces of evidence
    about the best run:
    - `selection` discounts its Sharpe ratio for the number of runs it was chosen from
      (`SelectionBiasStatistics`, after Bailey and López de Prado's deflated Sharpe ratio). It
      reports the Sharpe ratio expected from the best of that many runs with no edge and the
      probability that the best run's is above it. Sharpe ratios here use returns between
      weekday closes, less the rules-off baseline's return when the definition has trade rules
      (so a base holding's own return is not credited to the rules), with no risk-free deduction, because the simulator carries equity across
      weekends unchanged and those days are not observations; they therefore differ from the
      headline Sharpe ratio. The runs are treated as independent, which overstates the level
      for related parameter values. A request may declare `priorTrials`, runs already made on
      the same data. A sweep run through `StrategyBuilderTrialService` against a saved
      definition also adds the distinct variants counted for it (`countedPriorTrials`); the
      plain sweep keeps no record of earlier studies. When a requirement
      is not met (fewer than 30 returns, one run, no spread across runs) the status says why
      and no figure is returned. A sweep whose probability is below 95% adds a warning.
    - `stability` lists the runs one grid step from the best along each parameter and the
      weakest of them as a share of the best objective. A neighbour at or below zero adds a
      warning.

    Both describe the sample only. Neither is a forecast, a statement that the research is
    statistically valid, or an input to promotion.
  - **Walk-forward** (`/walk-forward`): picks the best combination on each training period and
    scores it on the period after it, then totals the out-of-sample results. Before each period
    the rules see `warmupDays` calendar days of earlier history (default: the training length;
    `0` starts cold), so rolling series can signal from the first day. Nothing trades,
    is journaled or counts towards coverage during warm-up. Positions still start afresh in each
    period. Training requires an observed day. `embargoDays` leaves that many calendar days unused
    between each training period and its test. Warm-up still replays them, so set `warmupDays` no
    longer than the embargo to keep training prices out of the test's indicators.
    The two objective means use matched periods. The current study and saved research share
    `StrategyBuilderWalkForwardDiagnostics`, including selected overrides, observed coverage,
    sealed dataset identity when applicable, and the result with each test omitted. See
    [reading walk-forward evidence](../../docs/engineering/strategy-builder-research-evidence.md#reading-walk-forward-evidence).
    `StrategyBuilderStudyRunService` runs the same study in the background (`/study-runs`) and
    `StrategyBuilderStudyRunStore` keeps its state and result. `AddMeridianStrategyBuilderStudyRuns`
    starts the worker; only the workstation host calls it. See
    [running a walk-forward study in the background](../../docs/engineering/strategy-builder-research-evidence.md#running-a-walk-forward-study-in-the-background).
  - **Cost sensitivity** (`/cost-sensitivity`): the same run at several slippage levels, with
    the interpolated level at which the rule contribution reaches zero.
  - **Data sources** (`/provider-sensitivity`): the same run once per stored source, each on that
    source's bars alone (`StrategyBuilderResearchService.ProviderSensitivityAsync`). A first run
    on every stored bar finds which sources the instruments' bars came from. A source that holds
    no bars for one of the instruments is reported as `IncompleteCoverage` and not run; no other
    source's bars are substituted. Each pair of sources that ran is compared: per instrument, the
    days both have, the days their closes differ by more than `priceToleranceBasisPoints`
    (default 10, measured against the average of the two closes), the days only one has, and the
    widest difference with its date and both closes; the trades only one run entered, each with
    what the two sources' bars show on the entry day (`PriceDisputedThatDay`,
    `BarMissingThatDay`, or `EarlierDifference` when no same-day discrepancy was flagged); and whether net
    P&L or the rule contribution changes sign. `agreement` is `Identical`,
    `SameTradesDifferentResult` or `DifferentTrades`. Only closes are compared, so a difference
    in a day's open, high, low or volume shows up in the result and not in the disputed-day
    count. Sources that hold different days are named in a warning, since
    their runs then cover different histories. Two sources that agree can share the same error. At most six sources are compared;
    `sources` names which. When the unrestricted replay succeeds but the selection exceeds
    the limit or names an absent source, the refusal also carries `storedSources`. Clients can
    offer those names for a new request. The service checks availability again on every run.
    An empty restriction remains invalid and omission requests all sources.
  - **Which days mattered** (`/provider-sensitivity/days`): the run on `baseSource`, repeated once
    per disputed day with only that day read from `otherSource`
    (`StrategyBuilderResearchService.DecisiveDaysAsync`), and once with every disputed day replaced.
    More than 30 disputed days are refused with a tolerance that leaves 30 or fewer. Days are
    replaced at replay by `StudyReplayInputs.Substituting`, which reads no file twice and which no
    API caller can set. See
    [which disputed days mattered](../../docs/engineering/strategy-builder-research-evidence.md#which-disputed-days-mattered).
  - **Periods** (`/periods`): one run split by calendar month, quarter or year
    (`PortfolioStudyStatistics.SplitByPeriod`). Each period reports its change in value, the
    rules-off baseline's change, the difference (what the rules added), its return, the largest
    fall inside it and the trades that closed in it. The periods add up to the run's result.
    `concentration` names the best and worst period, the result without the best one and the
    best one's share of what the gaining periods made; a result that is at or below zero
    without its best period adds a warning. Periods are judged on rule contribution, or on net
    result when the definition has no trade rules or its rules-off run did not complete. A
    period counts as partial when no instrument had bars for more than a week of it at either
    end (four days for a month). The run's own warnings are repeated. The best period is picked in hindsight, so removing it shows
    dependence, not an expectation.
  - **Combination** (`/combination`): two to eight sleeves, each a builder backtest request
    whose starting cash is the capital given to it, over one shared window. Each sleeve runs on
    its own; the combined value on a day is the sum of the sleeves' values. No cash moves
    between sleeves, nothing is rebalanced back to the starting split and no orders are netted.
    The response gives each sleeve's share of capital, of net result (only when the combination
    gained and no sleeve lost) and of risk (the
    covariance of its daily contribution with the combined return over the combined variance;
    the shares add to one), the correlation of every pair's weekday returns, the combined
    volatility against the sleeves' own, each weighted by the share of the combined value it made
    up day to day (`diversificationRatio`),
    and the combined drawdown against the sum of the sleeves' own (`drawdownOverlap`). Symbols
    more than one sleeve names are listed with the shares one sleeve bought while another sold
    on the same day. Each sleeve's orders are held to the participation cap on its own, so
    sleeves trading one instrument can together exceed it; the response warns when instruments
    are shared. If any sleeve cannot run, nothing is combined. Each
    sleeve's own warnings are repeated under its label. The study describes the past of
    sleeves that never shared cash; it is not an allocation instruction, proposes no orders and
    grants no authority to trade.
  - **Placebo** (`/placebo`): one run's closed trades against the same trades entered on random
    dates. Each trade keeps its instruments, sides, leg weights and holding length; a draw
    moves every entry to a session chosen at random (seeded, 100 to 5,000 draws) and takes the
    mean close-to-close return per trade. The response gives the actual mean, the draws' mean,
    median, 5th and 95th percentiles (nearest rank) and standard deviation, the difference
    (`timingContribution`), a one-sided add-one p-value, a histogram of the draws and a
    reading. Both sides are priced at closes before costs; the run's net return per trade is
    given for reference only. It needs at least 10 priced closed trades and 30 sessions, and
    counts any trade it leaves out instead of treating it as zero. Trades are treated as
    independent, capital limits are ignored and nothing corrects for the number of variants
    tried. It is evidence about past timing in one sample: not a forecast, and no authority to
    trade. See [the method and limits](../../docs/engineering/strategy-builder-research-evidence.md#placebo-random-timing-comparison).
- A builder backtest response lists `dataSources`: per instrument, how many replayed bars came
  from each stored source (from the engine's `BacktestInputCoverage.SourceMix`). An instrument
  whose bars came from more than one source adds a warning, because providers can disagree on a
  day's prices and a signal near a change of source may reflect the change, not the market.
- `StrategyBuilderScanService` tries one definition on many instruments, each evaluation going
  through the same backtest path as a single run (at most 300 candidates):
  - **Universe scan** (`/scan/universe`): backtests the definition on each candidate and ranks
    them by an objective, with each candidate's data coverage. Candidates are listed explicitly
    (a symbol per instrument alias) or generated from symbols: every symbol for a one-instrument
    definition, every unordered pair for a two-instrument one. `allStoredSymbols` uses every
    symbol with stored daily bars in the window (`/scan/symbols` lists them).
  - **Signal scan** (`/scan/signals`): replays a lookback ending on a date and reports, per
    candidate, each series' latest value and whether each rule entered, was blocked (and why),
    is in a trade, or is quiet on the candidate's latest bar.
  - **Pair statistics** (`/scan/pairs`): for each pair, the spread's latest value, mean,
    deviation, z-score and mean-reversion half-life over a window, the correlation of daily
    returns, the share of days both traded, and each leg's median dollar volume. The spread is
    an expression over `A` and `B` (default `log(A.close / B.close)`).
- `StrategyBuilderSavedScanStore` keeps signal scans for rerunning (`/saved-scans`,
  `/saved-scans/{scanId}`, `/saved-scans/{scanId}/run?asOf=`), per tenant and company, at most
  100. Each run records which rules were signalling on which candidates, and the next run
  reports the signals that are new and those that have ended. Runs are on demand: nothing
  runs a saved scan unattended.
- `StrategyBuilderDividendStore` keeps cash dividends imported per symbol from CSV (a date column
  and an amount-per-share column) under `{dataRoot}/strategies/builder/dividends/`
  (`/dividends`, `/dividends/{symbol}`). An import replaces the symbol's history. A backtest
  uses it for an instrument only when the Security Master records no distributions for it and
  the request carries no cash events for its symbol: the payments are credited as cash and feed
  the dividend fields (`dividend_yield` and the like), so a yield comes from what was paid.
  Cash events in the request feed those fields the same way. `useStoredDividends: false` turns
  the lookup off.

A backtest request may carry `barSources`: only bars stored from the named sources are replayed
(`BacktestRequest.BarSources`; names match without regard to case, and a bar with no recorded
source is `UNKNOWN`). The run is refused, and nothing substituted, when those sources hold no bars
for an instrument. Without it every stored bar is replayed, so a session stored from two sources is
replayed twice: orders can fill against either copy and the copy read last sets the close. A
backtest now says so, per instrument, with the number of repeated sessions.
Copies of a session with the same source, prices, volume and price basis (two backfills of the same
days) are replayed once. Bars from a file named weekly, monthly or intraday are left out, and the run
says how many. A run whose instrument has only such bars is refused.

The routes are `/api/workstation/strategy/builder/{catalog,examples,validate,definitions,run-backtest,sweep,walk-forward,cost-sensitivity,provider-sensitivity,provider-sensitivity/days,periods,combination,placebo,scan/*,saved-scans,dividends}`.
Reads need `ViewStrategies` or `ManageStrategies`; saving, deleting, importing dividends and
running backtests or studies need `ManageStrategies`. A builder backtest is research: it records no run on its own and grants no authority to
trade. A recorded one can be added to strategy history (`StrategyBuilderRunPublisher`) as a research-only
run that promotion refuses.
- `AddMeridianStrategyBuilder` registers the builder's services; the workstation host calls it
  with its data-root resolver.
- `StrategyBuilderEvidenceService` and `StrategyBuilderEvidenceStore` keep research for a saved
  definition under `{dataRoot}/strategies/builder-research/`, partitioned like the definitions
  (`/definitions/{definitionId}/research` and below):
  - A **thesis** (`PUT …/research/thesis`): why the strategy should earn a return, where the
    return should come from, and the result that would mean the idea is wrong. Rewriting it adds
    a version; earlier ones are kept.
  - A retained single-backtest record carries `backtest.securityTermInputs` for four direct
    Security Master fields the primary strategy evaluated: preferred dividend rate and redemption
    price, and convertible conversion ratio and price. Each receipt keeps the security ID, source
    projection version, field path, exact decimal text and numeric operand used by the engine.
    An empty list means the run evaluated none of the supported recorded fields. Null or omitted
    means coverage is unknown. A definition override or a short-circuited expression does not
    count as a read. The projection was read for this research run and can postdate its simulated
    period. These facts establish input use without attributing a trade or return to the field.
  - **Evidence** (`POST …/research/evidence`): the service loads the saved definition, refuses
    (409) unless it is the revision the request names, runs a backtest, walk-forward study, cost
    study, sweep or source comparison on it (`kind`: `Backtest`, `WalkForward`,
    `CostSensitivity`, `Sweep`, `SourceAgreement`), and keeps the result with the window, capital
    and costs used and a snapshot of the definition. A request that carries its own definition is
    refused, so nothing a caller computed can be filed as evidence. A study that produced no
    result over any trading day is refused. A `SourceAgreement` record is the data-sources study
    above run on the saved revision, with the request's optional `priceToleranceBasisPoints` and
    `sources`. It keeps each source's status, net result, total return, trade counts and rule
    contribution, and for each pair the agreement, the trade counts, the differences, the two
    sign flags and the shared, disputed and one-sided days summed over the instruments
    (`StrategyBuilderSourceEvidence`); the per-trade and per-instrument lists are not kept, and
    the study's warnings stay on the record. A comparison the study refuses (an unknown source,
    a tolerance out of range) is not kept. One that ran on a single stored source is kept,
    because that is what the data showed. Records are written once under names that are never reused; nothing edits or deletes
    them, and overwriting or deleting the saved definition leaves them in place. A record whose
    snapshot no longer hashes to its revision is counted as unreadable and not read.
  - A **re-run** (`POST …/research/evidence/{evidenceId}/reproduce`) runs a retained backtest
    again on its own snapshot and assumptions and records whether the daily equity and fills
    were the same. A different result means something the run reads has changed (stored bars,
    dividends, corporate actions, Security Master records or the engine); the comparison cannot
    say which.
  - The **readiness review** (`GET …/research`) lists what is retained for the revision now
    saved. Mandatory lines: a runnable definition, a thesis, a backtest, a walk-forward study
    and a cost study. Advisory lines: what the trade rules added over the baseline, the variants
    tried, data findings the run reported, assumptions that flatter the result (zero costs,
    uncapped volume, income supplied with the request), whether the result depends on the data
    source (`source-agreement`), and whether the backtest has been re-run. The source line is
    satisfied when at least two sources ran, every stored source was compared, none failed, and
    every pair made the same trades, on a day both hold and at least one trade, with no change
    of sign in the net result or in what the rules added. It needs review when fewer than two
    sources ran (one source is a comparison that could not be made, not agreement), when a
    stored source was not compared or not run, when a pair made different trades, shares no day
    or made no trade, or when a sign differs or is unknown. A comparison that needs review
    still needs it once it is older than the age limit. Its detail gives the trades only one source made, the disputed days of the
    shared days and the difference in net result, and says that only closes are compared and
    that agreement does not show either source is correct. A definition without trade rules is
    read on its net result. Evidence
    older than `maxEvidenceAgeDays` (default 90) or a backtest whose re-run diverged is stale.
    Evidence counts only when it was run on a definition that trades the same: the economic
    fingerprint is the revision hash with the name, description and version label left out, so
    a relabel keeps the evidence and any other change supersedes it, with the differences
    listed (`StrategyDefinitionChanges`). The outcome is `EvidenceIncomplete` (mandatory
    evidence missing or stale), `FindingsToReview` (retained and current, with something a
    person must judge, such as rules that did not beat the baseline or a break-even inside the
    slippage the backtest assumed) or `EvidenceComplete`. There is no score.

  The review is a reading of retained research. It is not an approval, is not an input to
  promotion, and grants no authority to trade.

The routes are `/api/workstation/strategy/builder/{catalog,examples,validate,definitions,run-backtest,sweep,walk-forward,cost-sensitivity,provider-sensitivity,provider-sensitivity/days,periods,combination,placebo,scan/*,saved-scans,dividends}`
and `/api/workstation/strategy/builder/definitions/{definitionId}/research[/thesis|/evidence[/{evidenceId}[/reproduce]]]`.
Reads need `ViewStrategies` or `ManageStrategies`; saving, deleting, importing dividends,
running backtests or studies, and recording a thesis, evidence or a re-run need
`ManageStrategies`. A builder backtest or study on its own is research that records nothing;
recording evidence keeps the result. Neither grants authority to trade.

## Execution realism and result trustworthiness

### Shared order book replay

Set `BacktestRequest.OrderBookReplay` to use one depth budget per snapshot. For example,
a 50 ms arrival delay, one second of maximum age and half of the first ten price levels
after the queue reserve can be expressed as follows.

```csharp
var replay = request with
{
    OrderBookReplay = new OrderBookReplayPolicy(
        TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1), MaximumLevels: 10, Participation: 0.5m)
};
```

Only normal, two-sided, unlocked and uncrossed snapshots within the time window reach
the strategy. The observation must be at or after exchange arrival, and strictly after
submission with next-bar timing. A late receipt of a pre-arrival observation cannot
spend an immediate attempt or expire a next-bar Day order. For a valid book the engine
aggregates equal prices before reserving queue depth and flooring participation.
Eligible orders follow the bar participation priority rules. Only account-accepted
slices reduce the remaining quantity. Two market buys for seven shares each can
therefore receive seven and three from ten displayed shares. A new snapshot replaces
the entire budget. Events contain no order identities from which to reconstruct an
exchange queue. The policy does not change bar liquidity or create a valuation mark.

### Research evidence

The walk-forward optimizer compares training metrics only. Grid order resolves tied
scores. Stitched test windows must follow their training windows in date order, with
no overlaps, duplicate observations or simple returns below −100%. A total loss keeps
the compounded value at zero. The stitched Sharpe retains its population-deviation
and 365-day convention.

- `SecurityMasterBacktestAssetEventSource` connects the existing provider ingest/proposal pipeline
  to native portfolio replay. `ApplyStoredCorporateActions` defaults to true when the host has
  Security Master query services, unless explicit compatibility mode is selected below. Only
  confirmed, effective, non-cancelled revisions become automatic events. Identical economics are
  deduplicated and conflicting instructions fail before
  replay. Stored splits, USD dividends, return of capital, mergers and ticker changes are supported.
  Successor securities are followed after mergers, and later actions use the successor ticker.
  Unsupported action types, missing successor terms, non-USD cash and ambiguous same-day successor
  ordering require reviewed manual events with automatic loading disabled.
- `PopulateAssetEventsFromSecurityMaster = true` selects the explicit compatibility path instead
  of broad automatic loading. A supplied `AssetEvents` list, including an empty list, takes
  precedence. Without that list, the path requires `AdjustForCorporateActions = false` and a
  configured source. It uses the automatic source when the host has an identity query service, else
  `SecurityMasterAssetEventSource`, which has the same economic rules. Selecting this path never loads the
  events twice.
- Both paths bind the ticker's owner in the window, as the engine does, and follow confirmed renames using as-of
  successor details. A reader that cannot list owners is asked who held the ticker at the start of the window.
  Later reuse of a ticker does not transfer the original holding. The engine
  still refuses a window with multiple proven owners of one price stream and requires
  historical data for successor symbols. Missing
  successor data or unsupported actions stop replay with an action-specific diagnostic.
  Distributions require explicit USD. Return of capital uses `capitalReturnPerShare` before
  the legacy dividend field. Name changes alone have no portfolio effect.
- Actions stored under a merged duplicate apply to the survivor, once, also after the survivor's action was
  corrected or cancelled. The run is refused when the two ids
  state different terms for one action, or when a record-time cutoff would have to combine them.
- An imported security records only its present ticker. A stored change to that same ticker is skipped and
  disclosed as `symbol-change-not-replayed`.
- Existing evidence and descriptor fingerprints remain readable without migration. A fresh
  rerun of an older explicit request can produce different returns or fail validation because
  it now uses these stricter rules. Preserve the original evidence for comparison.
- Portfolio action accounting requires explicitly raw prices, including when explicit `AssetEvents` are
  supplied. Adjusted and unknown-basis bars are refused for an event-bearing replay so splits and cash cannot
  be counted twice. Stored dividends credit ex-date holders on the ex-date; payable-date settlement
  is not modeled. This economic replay uses currently retained confirmed Security Master revisions
  and makes no historical transaction-visibility claim. Provider proposals still require the
  existing ingest acceptance workflow; backtests never approve provider observations.

Every native day-end snapshot reconciles as-of trial balance, per-account cash, long lot basis,
short proceeds, and transfer clearing balances. Differences remain on
`BacktestResult.LedgerIntegrityBreaks`; `BacktestRequest.FailOnLedgerIntegrityBreak` aborts with
inspectable `LedgerIntegrityException.Breaks`. A run that completes with differences logs a warning
and adds a `ledger-integrity-break` Warning item to its bias disclosure, so every surface that shows
the result also shows that its books did not reconcile. Comparisons use the shared ledger balance tolerance
and include residual accounts for closed positions. Return-of-capital distributions reduce each
long lot/component's exact basis to zero before recognizing excess gain. `BasisReturned` stays
separate from income in cash-flow evidence and symbol attribution; short payments remain expenses.

Each run also screens its daily bars for splits it did not account for. An overnight move within 4%
of a 3:2, 5:2 or whole-number split ratio (or its reverse) that no applied action explains, and that
holds into the close, adds a `possible-missing-split` Warning item to the bias disclosure. The
previous close is first restated for the splits and cash the run applied, so a recorded split
replayed over already-adjusted prices is also caught. The screen never changes prices or postings,
and a genuine price collapse can trigger it. It does not cover splits smaller than 3:2, gaps longer
than 10 calendar days, dates with a merger or spin-off, runs without daily bars, or securities
mastered as something other than shares or funds.

Financing accrues on every calendar date using ACT/365 fixed. Margin interest is charged on the
debit carried into the day; short rebates and borrow fees then update that debit, so a fee that
overdraws an account bears interest from the next day and a rebate that repays it stops interest.
The short rebate (`FinancialAccountRules.AnnualShortRebateRate`, legacy
`BacktestRequest.AnnualShortRebateRate`) defaults to 0. Most accounts earn nothing on short-sale
proceeds, and the earlier 2% default credited every short position. A negative account rate
charges a general borrow fee. `BacktestRequest.ShortBorrowFeeRates` sets an annual fee per symbol
(hard-to-borrow names), charged net of the account rebate and posted as one `ShortRebateCashFlow`
with the net rate (negative for a charge). Symbol fees are part of the realism fingerprint. A run
that held short positions carries a `short-financing` bias-disclosure item. It is a Caution when a
net rebate was credited or any short had no net financing payment, and Info when all shorts incurred fees. Sharpe, Sortino, rolling replay
metrics, and stitched walk-forward metrics use the same 365-observation annualization because
the native snapshot series includes weekends. Trade cash flows contain only consideration;
commission cash flows carry fees separately, and their sum reconciles to the cash movement.
Fill models apply fixed, minimum, and maximum commissions cumulatively per order across all
accepted partial fills rather than charging each execution as a new order.

- `BacktestRequest.FillTiming` defaults to `NextBar`: an order can only fill against events
  strictly later than the event that generated it, eliminating same-bar look-ahead. Under
  next-bar timing a `Day` order expires at the end of the first day on which its symbol traded
  after submission (its intended session), so daily-bar strategies still fill. `SameBar` restores
  the legacy behaviour and is flagged in the result's bias disclosure.
- `BacktestRequest.FillConservatism` defaults to `Conservative`: limit orders require the bar to
  trade strictly through the limit (gaps fill at the open; a bare touch does not fill), and stop
  fills anchor to the worse of the stop and the open so they can never beat the stop price.
  `Optimistic` restores legacy touch/midpoint behaviour and is flagged in the bias disclosure.
- `BacktestRequest.DelistingPolicy` defaults to `LiquidateAtLastPrice`: positions in symbols whose
  data goes silent for more than `DelistingGraceDays` are force-liquidated at the last observed
  price adjusted by `DelistingHaircutPercent`, instead of being marked at a stale price forever.
  Every forced liquidation is recorded on the result. `BacktestRequest.DelistedSymbols` names
  symbols recorded as delisted. They are liquidated on data end even under `Hold`, but held
  through a gap that has later data inside the window, whatever the policy. The list
  is part of the realism fingerprint when given. Under `Hold`, a position kept open after its data
  ended is named in a `delisting-held` bias warning (`Engine/DelistingMonitor.cs`, backtesting-011).
  Strategy Builder runs hold thin names through gaps but pass the Security Master's inactive
  names as `DelistedSymbols`. Their response and retained evidence carry the run's own bias
  warnings and cautions (`BiasWarnings`), and the evidence review's assumptions check asks for
  review when there are any. Items the Builder states itself or that hold for every Builder run
  are left out: universe, in-sample, hold policy and corporate-action mode.
- Each strategy order records `DecisionPrice`, the symbol's last price when it was placed, and its
  fills carry it. `TcaReport.DecisionShortfall` measures the fills from those prices in basis
  points, as the execution journal does for paper orders. Under next-bar timing that includes the
  move from the decision bar to the fill bar. The backtest-to-paper parity check compares a paper
  run's decision cost with that figure when the parent backtest's fills or retained cost report
  carry it, then with the average slippage charged, and with the stated slippage otherwise
  (`StrategyRunCostComparison.Benchmark`, backtesting-005).
- Bar-midpoint fills scale `SlippageBasisPoints` by `1 + (high - low) / price x
  SlippageVolatilityMultiplier`. The multiplier defaults to 50, so 5 bp stated is 10 bp charged on a
  bar with a 2% range; 0 charges exactly the stated figure (backtesting-012). It is part of the
  realism fingerprint and serialized request only when it is not 50, so earlier hashes are
  unchanged. `TcaReport.EffectiveSlippage` and the `slippage` bias-disclosure item report the
  average charged to market fills. Sweeps accept it by name and QuantScript through
  `WithSlippageVolatilityMultiplier`. Named cost presets do not carry it. Market-impact fills charge
  the stated figure and add impact.
- Every `BacktestResult` carries a `BiasDisclosureReport` (fill timing, limit/stop realism,
  universe provenance/survivorship, corporate-action handling, Security Master gaps, delisting
  liquidations, in-sample caveat). UI surfaces render it as a bias-disclosure panel next to the
  numbers; keep it populated when adding new engine paths.
- `WalkForward.WalkForwardService` wraps `BatchBacktestService` in a walk-forward / out-of-sample
  harness: per rolling (or anchored) training window it sweeps the parameter grid, selects the best
  set by a configurable objective, evaluates it once on the adjacent unseen test window, and stitches
  the test windows into aggregate OOS metrics with train-vs-test degradation reporting.

### Cost and fill presets

`CostAndFillSettings` (in `Meridian.Backtesting.Sdk`) is the part of a `BacktestRequest` that a
named host preset governs: commission type, rate, minimum and maximum, slippage, market-impact
coefficient, volume cap, fill timing, and limit/stop fill conservatism. The fill model and
corporate-action handling stay with each launch route. `ApplyTo` copies the settings onto a
request; `Validate` refuses negative costs, a maximum below the minimum, slippage above 10,000 bps,
and a volume cap outside 0–1.

The host stores presets in `CostAndFillPresetStore` (`{dataRoot}/strategy-presets/cost-and-fill.json`,
atomic writes). A new host starts with the built-in **Default US equities** preset, equal to the
request defaults (5 bps slippage; $0.005 per share, $1 minimum, uncapped). Every change adds an
immutable version or moves the default, requires a reason, records the actor in the audit list,
and refuses a stale `ExpectedVersion`. Earlier versions are never rewritten, so a run that recorded
a version keeps meaning the same settings. Presets are host policy, never per-user preferences:
`GET /api/strategies/cost-and-fill-presets` needs strategy access; creating, revising and changing the
default need `ModifyConfig`.

Designer backtests resolve the chosen preset (or the host default) and record `costPresetId`,
`costPresetName` and `costPresetVersion` in the run's parameters; run detail shows them on the
assumptions card. Designer runs therefore include the default preset's costs, where they were
previously fixed at 0 bps slippage. QuantScript, WPF backtests and paper sessions do not use presets
yet. Paper sessions charge from the host's `PaperTrading:Costs` options and record the resolved rates
on each session (see `src/Meridian.Execution/README.md`).

In the browser workstation, **Settings → Backtest Costs** (`/settings/backtest-costs`) lists the
presets, shows each one's settings and full version history, and lets a config editor create a
preset, save a new version (with a reason, against the version they saw; a concurrent save is
refused and the list reloads), or make another preset the host default. The Designer's backtest
form has a **Cost and fill preset** picker: leaving it on the host default sends no preset, so the
server resolves the default at run time; choosing a preset sends its id.

The WPF desktop has the same editor on **Settings → Backtest Costs** (`CostAndFillPresetsPanel`),
calling the same API. Its labels, validation and error text come from
`CostAndFillPresetPresentation` in `Meridian.Ui.Services`, which the browser's
`settings-cost-and-fill-presets.form.ts` mirrors. The WPF Backtest page still runs with the request
defaults and does not record a preset.

### Paired execution experiments (EX-MATH-06 and EX-MATH-07)

[ExecutionExperiment.Run](Research/ExecutionExperiment.cs) compares two-slice schedules offline.
Pass ordered, non-overlapping sessions in one symbol and currency. Each has an even signed parent,
a common decision price, two submission times, historical depth frames and a horizon mark. The
forecast predicts the price return from reference to mark in basis points before adjusting for side.
Supply the first VWAP volume weight from information known at the start. Actual fills, future volumes
and the mark cannot determine the schedule. The [calibration](../Meridian.Backtesting.Sdk/README.md#frozen-conformal-intervals-ex-math-07)
precedes all sessions, including the first `PlaceboLag` held-out sessions reserved for lag history.

```csharp
using Meridian.Backtesting.Research;
using Meridian.Backtesting.Sdk;
using Meridian.Execution.PaperMatching;

var fit = ConformalCalibration.Fit(split, calibrationRows);
var design = new ExecutionDesign("depth-release/1", TimeSpan.FromMinutes(1), 5m,
    new(BlockLength: 5, Replications: 4999, Seed: 77), PlaceboLag: 2, ReferenceTilt: 0.10m);
var fills = new ExecutionAssumptions(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(1),
    QueueAhead: 0.25m, Participation: 0.10m, Levels: 3, FeePerShare: 0.01m);
var report = ExecutionExperiment.Run(sessions, design, fit, fills);
var stressed = ExecutionExperiment.Run(sessions, design, fit, fills with { QueueAhead = 0.5m });
```

Choose all inputs before replay. Each arm independently starts with the same account and frame tape.
`ExecutionComparison.Run` applies IOC depth, latency, fees and funds checks. Its `Study` measures
both children from the same decision price and values missed shares at the horizon. Misses stay in
the sample. No retry, live order, ledger entry or strategy promotion occurs.

| Arm | First child, as a share of the parent before whole-share rounding |
| --- | --- |
| A Twap | Half |
| B ReferenceWithSignal | Half plus or minus the reference tilt. Zero by default makes B a fixed-schedule negative control |
| C MatchedControl | Same two requested sizes as D, in seeded random order |
| D Adaptive | Half plus the adaptive tilt for an adverse forecast, minus for favorable, unchanged for zero or missing |
| E ShiftedPlacebo | D's rule using an earlier point, without wrapping across the sample |
| Vwap | Prior volume weight, rounded and bounded to leave a positive second child |
| Conformal | D when the gate accepts, otherwise A |
| Mpc | Two-period ExecutionOptimizer with the same child cap, forecast delay cost and quadratic impact. The second request is the remaining planned size |

Positive savings favor the alternative. Activity is A minus C, signal is A minus B and their interaction
reconciles both to A minus D. Shapley shares split the interaction equally. Compare C minus D for signal
value at matched requested activity and E minus D for sensitivity to timing. Matching controls intended
volume and intensity, though exposure through time can differ. Inspect `Balance` for missing forecasts,
placebo size differences and realized fill mismatches. Affected control contrasts retain means and
withhold bounds. Serial dependence can preserve information in lagged forecasts.

Costs are bps of requested decision notional. The summaries report equally weighted session means,
sample variance, nearest-rank p95, total traded notional, fully completed session fraction and pooled
share fill fraction. Paired means use 12 decimal places. Pointwise circular block intervals reuse
the same seeded session draws. Check status before interpreting bounds. Small, constant or degenerate
samples provide no reliable interval. Coverage includes rejected wide intervals and reports gaps.
Neither the intervals nor the [synthetic tests](../../tests/Meridian.Backtesting.Tests/ExecutionExperimentTests.cs)
establish performance on a specific market.

### Controlled strategy attribution and paired comparisons

Use [StrategyStudy](StrategyBuilder/StrategyStudyModels.cs) with completed native
backtests. Keep every input run. The study reads immutable evidence supplied by the
caller and produces no orders, promotion evidence or live performance claims.

```csharp
using Meridian.Backtesting.StrategyBuilder;

StrategyStudyRun Run(string id, BacktestResult result) =>
    new(id, datasetIdentity, fixedControlsId, "USD", result);

var baseline = Run("baseline", bothOff);
var selection = Run("selection", selectionOnly);
var rules = Run("rules", rulesOnly);
var combined = Run("combined", bothOn);
var effects = StrategyStudy.Attribute(["selection", "rules"],
[
    new(baseline, []), new(selection, ["selection"]),
    new(rules, ["rules"]), new(combined, ["selection", "rules"])
]);
var comparisons = StrategyStudy.Compare(baseline, [selection, rules, combined],
    new StrategyComparisonSettings(BlockLength: 7, Replications: 4999, Seed: 71));
```

**Controls.** The dataset ID identifies the data release. Use the sealed dataset
identity when present. The controls ID identifies fixed strategy code, parameters
and assumptions outside the declared interventions. Match capital, currency,
universe, UTC closes, source restrictions, input revisions, warm-up evidence and
execution and financing assumptions. The code checks retained evidence and cannot
prove that the labels identify the actual interventions. Use one common investable
universe even when the selection rule trades different subsets. Do not mutate
records while analyzing them.

**Attribution.** Supply each of the 2ⁿ combinations exactly once, including the
empty and full sets, for one through ten factors. The empty set is the baseline.
Möbius inversion isolates each subset's incremental contribution. The Shapley
share of a factor receives an equal part of each interaction involving it.
For baseline, selection, rules and combined net profits of 10, 26, 16 and 50,
the interaction is 50 − 26 − 16 + 10 = 18. The respective shares are 25 and 15.
Shares plus the disclosed decimal division residual reconcile to the 40 change.
Return contributions divide by common initial capital. Model market exposure
or a funding rule as an explicit intervention to study its interactions.

**Economics.** All amounts are signed. Trading includes fill prices and excludes
commissions and funding. Funding includes cash interest, margin interest and
short rebates or borrow charges. Net equals trading plus commissions plus funding.
The optional execution-price component compares unit-priced fills to retained
decision prices. It is already in trading. Adding commissions to that component
gives the separate execution breakdown. Missing decisions or face-value quotes
leave that breakdown unknown. Inspect measured fill counts. Never subtract a
charge from net equity a second time. Trade, commission and funding postings must
match a declared account and the relevant UTC close. The principal must follow the retained lot terms, with
face value priced per hundred. Legacy records without terms support unit prices
only. Orderless exits, including total write-offs, must match the delisting
disclosure and remain in net performance.

**Inference.** Declare the whole family before seeing outcomes. The estimand is
the mean difference in paired daily net simple returns, distinct from the change
in terminal return. The first close uses initial capital. Retain every calendar
day, including weekend carry. The existing seeded circular block bootstrap draws
common index blocks after differencing. Choose block length for the dependence
horizon and check sensitivity. Length one assumes independent periods.
Intervals are pointwise percentiles. Two-sided centered p-values include the
finite-replication correction. Holm step-down tests use the entire family size,
including unavailable comparisons. Reordering candidates leaves results unchanged.

Inspect `Status`, `Coverage.Disclosures` and nullable `Inference`. Descriptive
differences can remain available when warnings, unassessed session coverage,
fewer than 30 observations, fewer than four complete blocks, inadequate p-value
resolution or degenerate resamples prevent inference. The limits are screening
rules. Nonstationarity, selection outside the declared family and unmodeled
costs still affect interpretation. Validate conclusions out of sample.

### Retained sweep comparison identity

Studio sweep records retain each run's parameter values while a versioned experiment fingerprint
excludes point values and includes invariant window, universe, native request and cost configuration.
The native request uses source-generated JSON with the existing `sweep-v2` serializer contract;
property names, enum representation, decimal scale and dictionary order retain their hash semantics.
Read models additionally separate strategy, engine, dataset, feed and mode. Legacy fingerprints remain
exploratory and are not heuristically merged. Objective rankings honor the named supported metric;
unknown objectives do not substitute final equity. Returned parameter coordinates support the browser
sensitivity grid, with explicit history-limit and absent expected-grid warnings. This is retained-run
analysis, not a new supported host sweep-launch workflow or promotion authorization.

## API / contract notes

- Drawdown currency and percentage maxima are tracked independently, including the decline from
  initial capital to the first snapshot. Recovery days and Calmar follow the worst percentage
  episode. Calmar is zero when no percentage drawdown can be measured. Backtests and portfolio
  studies both use `Meridian.FSharp.Trading.PerformanceStatistics` for drawdown. Sharpe and Sortino
  share a dated excess-return series with a 365-day year and the configured fallback rate.
- `BacktestRequest.OrderBookQueueAheadFraction` feeds `OrderBookFillModel` when order-book
  execution is selected. The model infers a bounded queue-ahead quantity from each visible L2
  level, reducing fillable depth without retaining per-order book state across large replay windows.
- An order-book snapshot also prices the symbol, at the midpoint of its best bid and ask, so a run
  with only order books values positions and charges short financing at market. A book with an empty
  side, crossed sides or a market state other than `Normal` leaves the earlier price in place. A
  trade or quote older than the current book still reaches the strategy but does not replace the
  book's price. Once a symbol has a daily bar, books no longer price it: bars are stamped at the start
  of their session and may be adjusted, so a book would replace the official close
  (`Engine/BacktestEngine.Streaming.cs`).
- `BacktestRequest.WarmupFrom` replays events from an earlier date to the strategy before
  `From`. `IBacktestContext.IsWarmingUp` is true while they replay, and the strategy gets a
  day-end callback for each warm-up day. Orders placed then are discarded, reported through
  `IBacktestOrderTerminationObserver` and counted in a `warm-up` bias item. Nothing fills and no
  snapshot, cash flow or metric is recorded before `From`, so equity on `From` is the initial cash.
  The warm-up start is part of the realism fingerprint. Canonical corporate-action replay refuses
  it (`Engine/WarmupReplay.cs`). The composed strategy only advances its rolling series on
  warm-up days. Warm-up bars are screened for missing splits like the window's, but they cover no
  session of the run. A stored split after a symbol's first warm-up bar adds a `warm-up-split`
  warning, and stored actions that cannot be read add a caution. A run bound to a sealed working set verifies and reads its partitions from
  the warm-up start. When the set starts later, the warm-up starts with the set and the `warm-up`
  item becomes a caution that says so. The same happens when a ticker named another security during the
  warm-up: it starts, for every symbol, on the first day all tickers name their current one.
- `BacktestRequest.MaxParticipationRate` caps per-bar participation for bar-midpoint and
  market-impact fills. It defaults to `0.10` (`BacktestDefaults.MaxParticipationRate`), so by default
  orders take at most 10% of a bar's traded volume. Set it to `0` to restore the historical
  full-fill behavior and reproduce older results. A bar with no traded volume fills nothing,
  capped or not (`FSharp.Trading/FillLiquidity.fs`). Positive values leave oversized orders working
  across bars when partial fills are allowed. Every run's bias disclosure carries a `liquidity` item.
  It says whether a cap applied, and how many traded bars had more than 10% of their volume filled
  and the largest share any bar gave. It is a caution when the run was uncapped, and a warning
  when any bar went above 10% (`Engine/BarParticipationTally.cs`, backtesting-009).
  The cap is one budget per bar and symbol, shared by every working order in that symbol:
  `floor(bar volume × rate)` shares in total, buys and sells together (`Engine/ParticipationBudget.cs`).
  Orders draw on it in a fixed priority: orders without a limit price first, then buys before
  sells, then price priority (highest buy limit, lowest sell limit), then submission time, then
  placement order. Four resting buys under a 2% cap on a 1,000-share bar therefore fill at most
  20 shares together. Before this, each order was capped on its own, so several resting orders
  could each take the whole cap; runs with more than one capped order in a symbol now report
  fewer fills. A capped market (day) order's remainder expires at the session end (see the
  interop assessment §5c). For L2 execution each order sees the full snapshot by default.
  Set `OrderBookReplay` to share displayed depth as described above.
- `OrderRequest.TargetLotId` nominates the open lot a closing sell may relieve; the engine stamps
  it on every fill of the order. With `LotSelectionMethod.SpecificId` the nominated lot is
  relieved first. An account whose `FinancialAccountRules.RequireNominatedLot` is set refuses the
  fill when that lot is missing or holds less than the quantity sold, instead of falling back to
  FIFO, so inventory a strategy keeps separately (a core holding) cannot be sold by mistake.
  A SpecificId close that names no lot (the rule only checks a nominated one), or that names a
  lot that is not open while the rule is off, is still relieved FIFO, but the run logs a warning
  and adds a `lot-specific-id-fallback-fifo`
  Caution item to its bias disclosure with the count and symbols. A close that relieves every
  open lot on that side (a full exit or a delisting liquidation) is not counted, because the lot
  named cannot change what is relieved. `LotSelectionMethodMapping`
  maps `LotSelectionMethod` to the canonical `OpenLotReliefMethod` and declares this support.
- `FinancialAccountRules.SettlementDays` and `BuysRequireSettledCash` model a cash account. Sale
  proceeds (net of commission) enter cash at once but stay in
  `FinancialAccountSnapshot.UnsettledProceeds` until the given number of weekdays after the trade
  date (exchange holidays are not modelled); `SettledCash` excludes them. With
  `BuysRequireSettledCash`, a buy whose cost plus commission exceeds settled cash is refused. The
  defaults (0 days, off) keep immediate settlement. These rules, when set, are part of the run's
  account-financing fingerprint.
- The bar-based fill models honour time-in-force the same way the order-book model does. An
  `ImmediateOrCancel` or `FillOrKill` order is resolved on the first bar it is executable: IOC keeps
  what filled and cancels the remainder, FOK fills completely or is cancelled with no fill, and
  neither stays working on later bars. An order with `AllowPartialFills = false` never ends
  partially filled, including when market-impact slices are skipped for crossing the limit price.
  The replay engine acts on that result: an order the fill model cancels, and an immediate order
  whose generated fills the account rejected, is removed from the pending set and cannot fill on a
  later event. This applies to every fill model, including the order-book model.
- On the order-book model, a `FillOrKill` order is checked against the total executable depth
  (within its limit, after queue-ahead): when the levels together cover it, it sweeps them level by
  level and fills completely, even if no single level could take all of it; otherwise it is
  cancelled with no fill. Before this, such an order was killed unless the best executable level
  alone covered it, so backtests with order-book execution and multi-level FOK orders now report
  fills they previously did not. A resting order with `AllowPartialFills = false` still fills only
  from a single level.
- `Meridian.FSharp.Trading.FillRules` determines stop activation and bar reference prices.
  `FillPricing` applies fixed or volatility-adjusted slippage to market prices and checks
  positive prices and order bounds both before and after rounding. Replay uses the tick
  effective at the attempt and rounds ties to even. The activation bar of a conservative
  stop-market cannot improve on its stop. Without a tick, impact prices use four decimal
  places and the other models retain their original precision.
- `FillLiquidity` sizes participation and impact slices and discounts queue depth. Book
  preflight and execution apply the same price and quantity checks. `BarTimeInForce`
  reconciles trigger state and accepted fills. A declined price consumes no commission,
  participation budget or position quantity.
- `TransactionCosts.ReplayCommission` retains full precision for per-unit and percentage
  schedules. The model supplies the cumulative order quantity and weighted average,
  including the percent-of-par conversion for face-value instruments.
- `MeridianNativeBacktestStudioEngine` stamps native engine output through
  `CanonicalBacktestResultNormalizer.FromNative`, matching the metadata contract used by
  QuantConnect Lean imports.
- `BacktestStudioRunRequest`, `BacktestStudioRunHandle`, `BacktestStudioRunStatus`, and
  `IBacktestStudioEngine` live in this module so native and external Studio engines share the
  Backtesting-owned orchestration contract instead of depending on the application layer.
- `BacktestStudioRunRequest` carries the declaration contract consumed by
  `BacktestStudioRunOrchestrator`: operator acceptance requirements plus categorized retained
  evidence, accounting-record, approval, paper-validation, and governed-report URI declarations.
  Invalid declarations fail before its engine is invoked or a strategy-run entry is recorded, but
  this contract-only path is not host composition, Vault-authority resolution, or W6 closure proof.
- `BacktestPreflightService` consumes the shared `ISecurityValidationGateService` contract from
  `Meridian.Contracts.Services`, keeping Security Master trust-gate validation optional for hosts
  while preserving fail-closed preflight behavior when the gate reports blocking issues.

## Unitized lots

`SimulatedPortfolio` keeps open and closed lot quantities as `decimal` and carries each lot's unit
kind and multiplier, so fractional crypto units, contracts and face value share one lot shape with
execution and the ledger (`IUnitizedLot`).

## Benchmarks and performance

- `BacktestEngine` opens one replay per distinct resolved storage root. Symbols using the flat or
  provider/date fallback share one external sort, which includes only their selected events rather
  than copying the full data root for each symbol. Per-symbol directories remain scoped sources.
- `MultiSymbolMergeEnumerator` uses a heap across replay sources and a single-stream fast path
  when all symbols share one source, avoiding per-event heap churn on large historical windows
  while preserving cancellation, full timestamp precision, symbol ties, and enumerator disposal.
- Corporate-action adjustment in `BacktestEngine` uses a two-pass path: it persists the exact
  filtered mixed-event stream to a temporary JSONL snapshot while retaining its historical bars for
  plan preparation, then streams execution from that snapshot. This prevents preparation/execution
  drift without retaining non-bar market events in memory. Unix snapshot files are created with
  owner-only read/write permissions and are removed on completion, failure, or cancellation.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-BACKTESTING -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-RETAIN-001` | Dependency-aware market-data retention and sealed research working sets |
| `W3-CONT-001` | Research to paper continuity |
| `W5-MASSET-001` | Multi-asset operational coverage proof lane |
| `W6-BTSTUDIO-001` | Backtesting studio evidence loop |
| `W10-PERF-001` | Portfolio and investor return measurement |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-BACKTESTING -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj --filter "FullyQualifiedName~CorporateActionAdjustmentServiceTests" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~SecurityMasterContractOwnershipTests" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj --logger "console;verbosity=normal"
dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj --filter "FullyQualifiedName~BacktestPreflightServiceTests|FullyQualifiedName~MeridianNativeBacktestStudioEngineTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~BacktestStudioRunOrchestratorTests" --logger "console;verbosity=normal"
# External engine interop; set MERIDIAN_NAUTILUS_PYTHON to also exercise the real NautilusTrader engine
dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj --filter "FullyQualifiedName~Meridian.Backtesting.Tests.Interop" --logger "console;verbosity=normal"
```

## Change rules

Keep backtesting deterministic and separate from live broker actions.

## Related docs

- `docs/source/generated/source-roadmap-traceability.md`
- [`archive/docs/plans/waves-2-4-operator-readiness-addendum.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/waves-2-4-operator-readiness-addendum.md)

## Retained input-quality snapshots

Replayed prices retain repair and range-level quality facts from the existing verified backfill batch receipt. The receipt address includes optional quality evidence before rows are stamped; legacy absent evidence retains its previous hash. Equal-time duplicate rows pin a deterministic verified revision before strategy execution, so file enumeration order cannot select a different quality assessment for identical prices. Later unverified marks do not inherit an earlier bar's repair claim. The quality assessment range, calculation time and threshold remain inspectable; missing or out-of-range assessments stay unknown. `BacktestInputQualityEvidenceTests` covers the capture boundary.
