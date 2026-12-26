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
  rows, emits trace entries, and compiles QuantScript source.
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
- `POST replay`
- `POST run-backtest`

Draft mutation and backtest execution require `ManageStrategies`. Backtest execution also requires
Quant Lab to be enabled; otherwise the endpoint returns `503`.

## Observation replay

In Strategy Designer open **Historical replay · staged equity rotation**, load the template and
select **Replay observations**. The editor is independent of the prototype canvas. It fetches
`staged-rotation` from the server template catalog, edits that same document and posts it with
cash and a matrix of observations. Pin a baseline, change the exposure limit to
`PORTFOLIO_WEIGHT <= 0.10` and run again. The projected guard blocks the purchase and leaves
$10,000 in cash. Download replay inputs to retain the exact request for another run.

A client with ViewStrategies or ManageStrategies can send [this example request](staged-rotation.json) to
`POST /api/workstation/strategy/designer/replay`. The C# equivalent uses the same contracts.

```csharp
var request = JsonSerializer.Deserialize<DesignerReplayRequest>(json, JsonSerializerOptions.Web)!;
var result = DesignerReplay.Run(new StrategyDesignService(), request, cancellationToken);
```

Check `Error` before using rows. A refusal returns HTTP 400 and no rows. The revision uses the
existing Designer document hash. The input hash also binds the next-mark model version, initial
cash, session dates and decimal prices in declared symbol order. Dictionary order and the wall
clock have no effect. Preserve the request and code version for reproduction. A hash alone cannot
reconstruct the data.

### Choice of execution contract

The design document already carries ordered cells, field references, parameters and a universe.
The Strategy Engine registry describes run prerequisites. It lacks per-event evaluation and
position ownership. The generated QuantScript proof prints document metadata and cannot establish
a trading result. Translating rules into a second script or a browser evaluator would duplicate
the live compiler's short-circuit, cold-field, attribution and projected-risk semantics.
Observation replay therefore drives the existing Designer strategy through the SDK context,
supplying synchronized session observations and simulated fills. The same compiled rule tree
also handles market events on the existing execution path. Live callbacks can arrive intraday
and actual fills can differ. Replay grants no execution authority and stores no promotion evidence.
The QuantScript proof endpoint refuses staged rules.

### Rule and fill semantics

- Visual and formula filters apply continuously. Add paired `entry-rule` and `hold-rule` cells
  with purpose `filter`. All active gates must pass. A flat symbol needs the entry conditions.
  An attributed fill activates holding conditions. A failed holding condition requests exit.
  A partial entry still needs entry authorization for its unfilled remainder. Universe filters,
  breadth, ranking and risk limits continue to apply in both phases.
- `PRIOR_CLOSE`, `SMA_5D` and `HIGH_5D` use the last completed close, mean of five completed
  closes and maximum of five completed closes. A new observation in the same live session
  updates its provisional close. A missing window is indeterminate. An indeterminate candidate
  suspends cross-sectional selection. Numeric constants can be thresholds or scalars. A price
  divided by a price yields a ratio. Reject mixed price/ratio comparisons and sums, squared
  prices and inverse prices. Returns, volatility and weights use fractions.
- Provide strictly increasing dates and a complete positive mark for each declared symbol.
  The caller owns the session calendar. Fill pending orders in submission order at the next
  supplied marks, reject unaffordable purchases, mark holdings, then evaluate the whole row
  once. Declared order breaks score ties. A pending exit occupies its slot until filled.
  Fixed shares, fixed notional and fractional AUM size entries only. Projected risk uses the
  decision price. A price gap can change actual exposure. Final pending orders stay unfilled.
- The cash book models whole-share long US equity/ETF orders in one currency. It excludes fees,
  slippage, dividends, splits, financing, short borrowing and external positions. Reference-data
  rules, contractual cash flows and multiple trade legs need explicit data and settlement
  semantics. Unsupported sources, conditional edges, code cells and equal-weight resizing fail
  compilation. The replay caps sessions at 5,000, symbols at 100 and cells at 64 with a 100,000
  combination budget for symbol × session × cell and expanded gates.

### Synthetic example

The first five observations are AAA at 100 and BBB at 50. Both break out on January 12.
BBB earns the single slot with 20% against AAA's 5%. A 20% allocation buys floor(2000 / 60)
shares. The hold gate uses the mean of prior closes, allowing a retreat below the breakout.

| 2026 session | AAA | BBB | Event | Cash | Equity |
|---|---:|---:|---|---:|---:|
| Jan 5–9 | 100 | 50 | Warm up | 10,000 | 10,000 |
| Jan 12 | 105 | 60 | Submit buy 33 BBB | 10,000 | 10,000 |
| Jan 13 | 100 | 55 | Fill buy, hold | 8,185 | 10,000 |
| Jan 14 | 100 | 49 | Submit sell 33 BBB | 8,185 | 9,802 |
| Jan 15 | 100 | 48 | Fill sale | 9,769 | 9,769 |

See `DesignerReplayTests` for exact assertions, prefix invariance and variant checks.

## QuantScript proof flow

The designer does not execute the prototype JavaScript runner. A compatible proof document compiles into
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
