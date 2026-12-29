# Strategy Builder Integration

## Scope

The browser Strategy workspace now treats `stock-strategy-build` as a product prototype and
requirements source, not as a vendored application. Meridian owns the runtime contract, storage,
validation, execution, and governance flow.

The first integrated surface is `/workstation/strategy/designer`.

## Imported Concepts

The pinned prototype baseline is `rodoHasArrived/stock-strategy-build` commit
`2826afc0dc5ca4590bf0860871acd45933088bad`. The v1 Meridian work imports these concepts:

- Cell-based strategy documents: visual, formula, code, governance, and options-payoff cells.
- AMX-style field catalog: mapped fields stay enabled when Meridian has a canonical source;
  unmapped AMX fields stay visible but disabled with an operator-facing reason.
- Formula autocomplete vocabulary: suggestions come from the enabled field catalog.
- Transitions and loop guards: backward or loop transitions require a bounded iteration count and
  rationale before execution.
- Run trace and governance proof: validation, cell compilation, generated QuantScript, dataset
  fingerprint, and review-packet handoffs are explicit response fields.
- Templates: equities momentum, investment-grade income, and options payoff are represented as
  Meridian design templates.

Prototype implementation details such as Spark KV, browser `localStorage`, Monaco, AG Grid,
Recharts, Phosphor icons, and JavaScript backtest execution are intentionally excluded from the v1
runtime.

## Runtime Boundary

`Meridian.Contracts.Workstation` defines the shared DTOs:

- `StrategyDesignDocument`, `StrategyDesignCell`, and `StrategyDesignTransition`
- `StrategyDesignTemplate` and `StrategyDesignFieldCatalogItem`
- `StrategyDesignValidationResult`, `StrategyDesignPreviewResult`, and
  `StrategyDesignRunBacktestResponse`

`Meridian.Strategies` owns design validation and durability:

- `StrategyDesignService` normalizes documents, validates fields and transitions, builds preview
  rows, emits trace entries, and exports native rules or legacy QuantScript source.
- `IStrategyDesignRepository` persists drafts.
- `JsonlStrategyDesignRepository` appends draft versions to
  `data/strategies/designer/strategy-design-drafts.jsonl`, using `AtomicFileWriter`.

`Meridian.Ui.Shared` exposes the browser workstation contract under
`/api/workstation/strategy/designer/*`:

- `GET templates`
- `GET field-catalog`
- `GET drafts`
- `GET drafts/{documentId}`
- `POST drafts`
- `POST validate`
- `POST preview`
- `POST run-backtest`

Draft mutation and backtest execution require `ManageStrategies`. Legacy QuantScript execution also requires
Quant Lab to be enabled; otherwise the endpoint returns `503`.

## Observation replay

In Strategy Designer, open **Historical replay · staged equity rotation** and load the example.
The research panel requests its template from `GET /api/workstation/strategy/designer/replay`.
Submit [the sample](staged-rotation.json) to the same path with POST. Both require strategy
view or management permission. A rejected input returns HTTP 400 without partial results.

This in-memory experiment is separate from executable Designer templates, saved drafts, paper
orders, backtests and promotion records. It shares the typed expression parser only. It models
one long equity position in USD with no costs, borrowing, partial fills or corporate actions.
The first five sessions warm up the prior-close, five-close mean and five-close high. Each later
session fills any pending sale before the purchase at the supplied price. A gap that breaks
the cash or weight limit rejects the purchase. Decisions use all symbols at once. Highest score
wins, with ordinal symbol order breaking ties. The final signal can remain pending.

The example buys 33 BBB shares at $55 on January 13 and sells them at $48 on January 15,
ending with $9,769. Pin the result, change the weight cap to 0.10 and replay to see the
purchase blocked. Download the request to reproduce a result. The input hash includes the
document revision, model version, starting cash and marks in date and symbol order.

## Executable rules

In Strategy Designer, open **Templates and backtest proof** and choose **New trend
rotation draft**. Edit the tickers, conditions, rank, exposure limit and sizing. Saving
checks the rules on the server. Reopen a saved revision or choose **New variant from
saved rules** to create a separate strategy ID. Select a brokerage account, dates,
starting USD cash, a next-bar cost preset, an acceptance criterion and a retained
Evidence Vault manifest. Run the proof and inspect the submissions, JSON and retained
run evidence. Changing inputs invalidates the displayed proof.

The document version `rules-v1` selects the closed compiler. Unknown `rules-*` versions
are refused. In this version `compiled.source` is the serialized design. SDK callers can
build the same DTO or deserialize it with web JSON options, call
`StrategyDesignService.TryCreateStrategy` and pass the fresh instance to
`BacktestEngine.RunAsync`. Use a new instance per run.

The hosted route reads the saved revision from tenant and company scope. Send the
account and dates as top-level `fundAccountId`, `from` and `to` and starting cash as
`parameters.initialCash`. Only `provider-bars/equities/daily` is supported. The replay
accepts up to 50 active USD equities over at most 366 completed calendar days. Every
symbol requires raw bars covering the exchange calendar and a window without corporate
actions. Under one data read lease the host retains each input snapshot, then binds
multiple symbols to an ordered manifest of their hashes. Single-symbol runs preserve
the original snapshot format. The strategy artifact, cost assumptions, scoped revision,
input hashes, simulated provenance and fill evidence remain on the native run. The
preview dataset fingerprint alone does not identify the observations.

### Semantics

- Visual and formula conditions use one expression tree. Literals can be price thresholds
  or scaling factors. Prices add to prices and divide by prices to yield ratios. Weights,
  returns and annualized volatility are fractions. Price plus weight, price squared and
  inverse price are refused. Boolean operators short-circuit. Missing values and arithmetic
  faults defer decisions. A failed condition removes a holding from the target set.
- `PREVIOUS_CLOSE`, `SMA_5D` and `RETURN_1D` use one, five and two completed observed closes
  respectively. Intraday observations update spot and restate the current close. Missing
  sessions are not imputed. Ranked selections wait for aligned windows. Include and exclude
  rules operate inside the declared universe, rank is descending and ties use declared order.
- `POSITION_OPEN` is zero or one. `POSITION_RETURN` is sign(quantity) times
  (spot / average cost − 1). It requires a filled position with positive cost. Use a
  short-circuited holding branch. Neither field can be projected in a pre-trade risk guard.
  Use `PORTFOLIO_WEIGHT` for exposure checks, including the projected order.
- `VolatilityBudget` sets entry shares to floor(equity × min(1, budget / VOLATILITY_20D)
  / spot). The budget is in (0, 1]. Cold or zero volatility yields no entry. This cap is
  per holding. Set breadth and risk controls accordingly. Existing holdings are not resized.
- Replay commits market orders to the next eligible observation. Live gateway timeout and
  cancellation behavior stays live-only. The response shows up to 100 recent submissions,
  separately from fills. An unfilled or expired order without a terminal callback leaves
  the symbol blocked. Inspect unresolved orders before relying on the run. A run without
  usable observations for each symbol or a complete selection is refused.

### Design choice and limits

The existing plan already handles composite gates, ranks, portfolio ownership and risk.
The workstation and SDK share this plan. Designer uses the composed SDK's
`StrategyUnit` for prices and ratios, with contextual literals and a narrower arithmetic
grammar. The composed SDK also supports portfolio stages, economic inputs and other
units. Translating those definitions to Designer would lose their semantics. The
existing paper rehearsal remains limited to a single long equity, price filters and
fixed shares. Simulated replay grants no permission to promote or place live orders.
Emitting executable C# would require another implementation of those semantics and script
isolation. A general state graph would also need transition ordering, concurrent actions
and restart semantics. This batch uses filled inventory as state and session rolls as events.
The compiler supports one equity or ETF trade intent. Hosted capture requires equities. Arbitrary code, state graphs, conditional
edges, non-equity contracts, financing and ledger cash signals remain outside the plan.
Those require authoritative schedules, marks, cash balances and routing conventions.

The synthetic endpoint test feeds two symbols with five flat sessions at 100, followed
by TESTX prices of 110, 111, 90 and 89. The breakout submits 18 shares on 10,000 USD at
20% sizing. A later observation fills the order. The loss triggers an exit for all 18.
The test checks fills, timing, negative net P&L and refusal of a cold replay. It also
checks that changing only the other symbol's bars changes the retained snapshot hash.

## Legacy execution flow

The designer does not execute the prototype JavaScript runner. A valid document compiles into
QuantScript and flows through the existing `IScriptRunner` seam. Successful proof runs record a
normal `StrategyRunEntry` with:

- `RunType.Backtest`
- `Engine = QuantScript`
- `DatasetReference` from the design document
- `FeedReference = strategy-designer:v1`
- `datasetFingerprint`, `designerDocumentId`, and cell count in the parameter set

The response carries promotion and run-review handoff routes so successful proof runs can continue
through the existing promotion and trading-readiness workflow.

## Browser Surface

The dashboard route uses the existing browser stack: React 18, lucide icons, local UI primitives,
`MetricCard`, `DenseDataTable`, and existing SVG chart patterns. It does not introduce the
prototype dependency stack.

The workbench includes:

- field catalog rail
- dense cell canvas
- selected-cell inspector
- template gallery
- transition map
- run trace and backtest proof panel
- embedded options payoff template panel preserving the previous option-leg payoff math

View-model code owns labels, disabled reasons, selected state, validation copy, route actions, and
live-region text.
