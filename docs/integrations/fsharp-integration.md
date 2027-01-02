# F# Domain Library Integration Guide

**Document Version:** 1.8.0
**Last Updated:** 2027-01-02
**Status:** Implemented
**Owner:** Architecture Team
**Reviewed:** 2026-12-21

---

## Overview

The `Meridian.FSharp` library provides type-safe domain models, validation logic, and pure functional calculations for market data processing. It leverages F#'s discriminated unions, pattern matching, and Railway-Oriented Programming to eliminate entire categories of bugs while maintaining seamless C# interoperability.

The examples below focus on the original market-data slice. Current ownership, domain/operations
kernels, and validation slices are documented in the [F# source README](../../src/Meridian.FSharp/README.md).
The library and its tests target .NET 10; use the SDK selected by [`global.json`](../../global.json).
The project tree below is an excerpt, not a complete inventory of the current library.

## F# project family

`Meridian.FSharp` is one of five F# projects. Each keeps its rules free of UI, broker and
persistence side effects; C# services supply inputs and apply results. Read each project's
README for its contracts and limits.

| Project | Owns | Project references | Referenced by |
| --- | --- | --- | --- |
| [`Meridian.FSharp`](../../src/Meridian.FSharp/README.md) | Market-data domain types, validation and calculations; canonicalization; promotion policy; pre-trade risk rules and portfolio risk; operations rules for approvals, continuity, provider degradation, report-pack validation and trading readiness; and Security Master, direct-lending and cash-flow interop | `FSharp.Pricing`, `Contracts`, `Identity`, `Execution.Sdk`, `Backtesting.Sdk` | `Application`, `Strategies`, `Backtesting`, `Risk`, `FinancialOperations`, `DataIntegration`, `Ui.Shared`, `FSharp.DirectLending.Aggregates` |
| [`Meridian.FSharp.Ledger`](../../src/Meridian.FSharp.Ledger/README.md) | Ledger types, posting and journal validation, period management, trade accounting, accruals, closing marks, corporate actions, fund economics, valuation, return measurement, and reconciliation matching, classification and case rules | none (only `FSharp.Core`) | `Ledger`, `Application`, `Strategies`, `Backtesting`, `Execution`, `Ui.Shared` |
| [`Meridian.FSharp.Trading`](../../src/Meridian.FSharp.Trading/README.md) | Strategy lifecycle and order transitions, broker and simulated order rules, paper matching and fill pricing, price selection, promotion readiness, and backtest/research statistics | `FSharp.Pricing`, `Execution.Sdk` | `Strategies`, `Backtesting`, `Execution` |
| [`Meridian.FSharp.DirectLending.Aggregates`](../../src/Meridian.FSharp.DirectLending.Aggregates/README.md) | Direct-lending contract and servicing aggregates and servicing schedules | `Contracts`, `FSharp` | `Application` |
| [`Meridian.FSharp.Pricing`](../../src/Meridian.FSharp.Pricing/README.md) | Normal distribution, European Black–Scholes premium, sensitivities and implied volatility, American binomial tree, volatility surface, and fixed-income revaluation and curve discounting | `Contracts` | `FSharp`, `FSharp.Trading`, `Application`, `Instruments`, `Infrastructure`, `Backtesting.Sdk` |

All five are exercised by `tests/Meridian.FSharp.Tests`. Pricing models also have independent
verification tests in `tests/Meridian.Backtesting.Tests/IndependentVerification/`.

```mermaid
flowchart LR
    PR["FSharp.Pricing"]
    FS["FSharp"]
    TR["FSharp.Trading"]
    LG["FSharp.Ledger"]
    DL["FSharp.DirectLending.Aggregates"]
    FS --> PR
    TR --> PR
    DL --> FS
    PR --> C["Contracts"]
    FS --> C
    DL --> C
    TR --> ES["Execution.Sdk"]
    FS --> ES
```

_Arrows point from a project to the project it references. C# references from `FSharp` to
`Identity` and `Backtesting.Sdk` are omitted for readability; the table lists them._

Pricing units matter when reading results. Volatility, rates and dividend yields are annualized
fractions; theta is per year and vega and rho are per unit change. The synthetic options chain
converts theta to a calendar day and vega to a percentage point. Use the American tree explicitly
where early exercise matters; continuous dividend yield is an approximation and no discrete
ex-date schedule is inferred. A missing curve point returns the first uncovered payment date
rather than a present value. See the [pricing README](../../src/Meridian.FSharp.Pricing/README.md)
for the full conventions.

## Replaying and reviewing financial decisions

### Selecting an observed price

`Meridian.FSharp.Pricing.PriceSelection.Evaluate` takes the retained hierarchy, raw observations,
security and account identifiers, security currency, valuation instant and an advisory tolerance expressed in percentage points. The application
service supplies the effective hierarchy and asks storage to enforce the knowledge cutoff.
Those two cutoffs answer different questions. A correction recorded tomorrow may describe
yesterday's market yet still be unavailable to yesterday's operator.

Version 2 groups trimmed source identifiers without regard to case. It retains
the latest eligible instant per source and excludes conflicting observations at that instant.
A conflict never revives an older mark. The first fresh source by configured priority wins.
If all usable sources are stale, the first stale one remains a flagged fallback. Age uses
elapsed whole days, including the configured boundary. The close service still applies its
own source dispersion, override, approval, and stale-price controls.

Version 2 requires unique priorities, distinct source keys and nonnegative age limits.
If quotation metadata is supplied, the basis, convention, status, settlement date and
settlement basis must be complete and agree with the price unit. A malformed latest
quote stays visible as `InvalidQuotation` with no comparison percentage. It cannot
corroborate another price or support close approval. Tied quotes from one source
can conflict. A close checks the price, units, quotation, currency and dispersion
of all retained observations, including rows present only in `QualityEvidence.Sources`.
A selected currency that cannot
be expressed in the security's currency gets `UnsupportedCurrency` and no median.
Consensus in the wrong currency cannot authorize a risk reference. The exact GBX
conversion for GBP instruments remains available. Closing a book still requires a
major-unit quote. Existing version 1 snapshots reproduce their original blockers.

The selected receipt carries optional `QualityEvidence`. Its median uses only positive,
fresh, comparable observations from the hierarchy. A source contributes at most once.
Different quote currencies, units, settlement facts and clean versus dirty bases cannot corroborate one another.
The default advisory tolerance is one percentage point. A deviation exactly on the limit
is within tolerance. The selector compares unrounded deviations. Legacy comparison
percentages still round to four decimal places. A missing or unrepresentable percentage
does not erase the original price.

| Decision | Meaning |
| --- | --- |
| Accepted | At least two eligible observations agree within tolerance and no review condition was found |
| RequiresReview | A selected price has limited corroboration, conflicting inputs, an outlier, or another quality concern |
| Rejected | Observations exist but none can support the configured selection |
| Unavailable | No eligible observations or usable hierarchy |

Confidence is high for three or more corroborating sources, moderate for two, low for a
review and absent for no selection. These are evidence counts and policy labels, not
probabilities of correctness. Two vendors can rely on the same underlying feed.
For example, marks of 100, 101 and 150 give a median of 101. A top-ranked mark of 150
remains the selection and receives an outlier flag. A close may still block it.

Use `GetGoldenCopySelectionAsync` with the original account and receipt ID for audit replay.
Legacy receipts without the optional field remain readable. The shared instrument passport
reports confidence, comparable-source count and outlier count. A request with no selection
still returns null through the existing C# pricing service. The pure selector exposes the
full reason list for diagnostics.

### Inspecting a selection offline

After a Release build of `src/Meridian.FSharp`, run the read-only preview from the repository
root. The first command demonstrates why 150 stays selected despite a median of 101.
The next two export the synthetic inputs and read them back.

```sh
dotnet fsi --exec scripts/dev/price-review.fsx
dotnet fsi --exec scripts/dev/price-review.fsx --example > /tmp/price-input.json
dotnet fsi --exec scripts/dev/price-review.fsx /tmp/price-input.json
```

Use only observations for the hierarchy's security and account that were known at the
intended cutoff. The offline file has no transaction log. It cannot establish when a
correction became visible. The preview applies the valuation date and reports the selected
observation, reasons, median, comparison percentages and confidence.
A missing selection produces JSON with a null `Selected`. A malformed file returns exit
code 2. The command does not contact providers, save receipts, or authorize valuations.

### Market data and simulation

`FSharpEventValidator.ValidateAt` and the existing single-tick `validateTradeAt` and
`validateQuoteAt` functions use a caller-supplied live clock with one second of skew.
For historical decisions use `ValidateReplayAt` in C# or `ValidationClock.Replay` in F#.
`validateAndFilterAt` and `partitionByValidityAt` apply that cutoff to the whole batch.
For typed feeds pass the same clock to `validateTradesWithClock` or `validateQuotesWithClock`
to retain valid ticks and collect every validation error in input order.
Use `validateTradeEventAt` and `validateQuoteEventAt` for deterministic error details.
These results carry zero validation duration. Live wrappers measure elapsed time.
Historical validation leaves the live ingestion and rejection counters unchanged.

An observation exactly at the cutoff is visible. One tick later is too late, even
for a relaxed symbol or a withdrawn quote. A positive nanosecond remainder on the cutoff
tick is also too late. The C# adapter checks the retained envelope, receipt, exchange,
payload and provider clocks before projecting ticks. A correction known after the
cutoff is unavailable. Missing receipt stamps on older rows leave the other checks in force.
The age limit applies to tick observations as well as the envelope.

F# bars are stamped at the start of the interval. A one-minute bar at 10:00 first becomes
available at 10:01. Explicit partial bars and empty or inverted windows fail validation.
For a daily historical row without an interval, replay waits for the next UTC midnight.
This conservative fallback does not infer an exchange's local closing time.

Historical fills reject observations even one tick after the decision. Session
analytics use a half-open time interval, ignore other symbols and require an opening mark
for full TWAP coverage when the first trade arrives late. Supply a stream identifier and
sequence numbers unique within each symbol, venue and stream. A conflicting sequence
invalidates the session even if one copy has an invalid price or quantity. Identical
copies count once. Spread dispersion uses the population standard deviation and
centers observations before scaling to preserve small differences between large prices.

`MarketQuality` reports liquidity, realized spread, percentiles and log-return volatility.
Effective and realized spreads require positive trade and quote prices and a bid below
the ask. An unrepresentable spread returns `None`. A realized spread can be negative.
`QuoteHealth.summarize` expects one symbol's selection evidence and reports per-provider
quality separately from connection telemetry. `ExecutionScenarios` simulates an all-or-none
fill at the crossing quote with fees, participation and slippage. Portfolio stress uses
one reporting currency, units per position and daily volume in the same units. Rate and
spread moves are basis points. Returns and volatility changes are fractions. Bond flows
use the supplied settlement schedule. Option scenarios apply the same spot, volatility,
rate and time changes as the single-holding model. For European options, a downward
volatility shock stops at 1% or the original volatility, whichever is lower. Expiry uses intrinsic value.
Later horizons require settlement instructions and are rejected. Exposures and
loss limits in these scenarios are mark-based, so derivatives still require the existing
notional, margin and trading gates.

### Bond prices and yields

`SecurityCalculations.solveYield` accepts a positive dirty price, a list of
`(yearsFromSettlement, cashAmount)` pairs and a nominal annual compounding frequency
from 1 through 12. Use the same face basis for prices and payments. For example,
`solveYield 100m [0.5m, 105m] 2` returns approximately `Ok 0.10m`. The annual rate
is a fraction. Negative yields are valid when the discount base stays positive.

For new F# yield and scenario calculations, retain `bond-pricing-math-v2` with the
inputs. `SecurityCalculations.YieldModelVersion` and `FixedIncome.BondPricingModelVersion`
expose that identity. `BondPricingMathV2` validates the entire schedule before
removing zero payments. It delegates to the shared pricing and yield routines
and only publishes a solved rate after repricing the rounded result.

The original `BondPricingMath` entry points keep `bond-pricing-math-v1` semantics
for retained analytics versions 1 through 3, settlement replay and lot calculations.
A v1 computation can refuse a price if a zero row has an unsupported discount
factor. Reproduce those decisions with the recorded model. Always check the
return value before using a v1 rate.

An invalid schedule, unbracketed target or excessive
price residual returns `Error` with a reason. `purchaseYield` and `bookYield` preserve
their option return type. Zero payments contribute neither discounted value nor
sensitivity and cannot restrict the simple-yield domain. Every row still needs
a positive time, the schedule needs positive aggregate cash, and signed obligations
require the separate signed cash-flow model.

### Accounting mark selection

`WaterfallMarkPriceSource.SelectAsync` returns the first available source. For daily
valuation, `SelectForValuationAsync` uses the resolved policy for both preview and
draft preparation. A missing mark advances. A tier with `ContinueIfStale = true`
may also advance past a documented real price that fails only the age limit.
The default is false. A future, undated, nonpositive, disputed or undocumented
price blocks selection. A simulated quote cannot replace a skipped real price.
The default registry still uses cross-checked historical closes.

`PreviewWithSourcesAsync` reports the policy and ordered source attempts for each
position priced, including misses, from the same read as its freshness summary.
An ordinary source, including a cross-checked close, records one attempt. Holdings
excluded before pricing have no source lookup. You can supply a report
timestamp when replaying fixed inputs. The request's `AsOf` controls valuation.
The preparation run also exposes `SourceSelections`. If all
eligible tiers fail, the rejection keeps the original evidence. The ledger
rechecks each skipped mark before projecting a selected price. Drafts include
`rejected-stale-mark` references separately from `price-mark` and bind the skipped
observations to the retry identity. Only the selected mark changes carrying value.
Drafts without skipped marks keep their previous fingerprint.

### Fund review, lending and reconciliation

`PortfolioValuation.Evaluate` rejects incomplete FX coverage. Supply approved marks and
signed total bases. For `FundReview.project`, pass a pre-fee valuation and fee inputs
for the same period to avoid double charging. Specify currency minor units, a positive
year basis, and validated tier weights summing to one. The last tier has no cap.
`FundReview.attribute` expects both sets of weights to include cash and sum to one.
Merger consideration excludes tax-lot treatment.

`LoanScenarios.evaluate` requires positive scenario probabilities totaling exactly one,
ordered due dates, contractual year fractions, positive discount factors and explicit
floating fixings. Opening principal, scheduled repayments and prepayments must each fit
the currency's minor units. Specify residual recovery as a fraction of remaining principal on the
final date. The impairment estimate compares principal with expected discounted cash.
`DirectLendingAggregateInterop.PreviewMixedPayment` computes the allocation,
balances and available credit without issuing IDs, reading the clock or advancing
a servicing revision. `ApplyMixedPaymentAt` records the same economics with explicit
evidence. A payment requires a positive amount and an effective date.

Servicing commands offer explicit-time entry points. Retain the command clock, drawdown,
accrual, transaction and allocation IDs. Supply allocation identities in emitted order.
Live convenience methods generate these values at the interoperability boundary.

Rebuild the accounting calendar with `generateCalendarMonthPeriodsWithIds` and twelve
ordered month IDs. `closeWithId` retains the original close identity. Applying a close
checks the period ID and prior status to prevent misapplied or repeated events.
C# callers can use `LedgerInterop.GenerateCalendarMonthPeriodsWithIds` and
`LedgerInterop.TryClosePeriodWithId`. A close needs a retained event ID, a nonempty
period ID and a recording time at or after opening.

Use `classifyBreaksAt` and `classifyAllWithIds` with the original break identities.
Each candidate needs a unique, nonempty ID, even for exact matches. Supply the run
ID and recording time. Only emitted breaks require break IDs. A nonzero receipt against a zero expectation is unplanned
cash. `reviewGroups` proposes matches within account, security, settlement reference,
currency and direction. It cannot post or resolve a case. `PromotionReadiness` supplements
existing approvals with replay evidence, a regression limit and a retained rollback target.

### Local verification

Run from the repository root with the pinned .NET SDK. The F# suite includes generated
checks for age boundaries, price selection, bond repricing, stop orders, slippage,
stale-mark fallback, payment conservation and reconciliation order independence.

```sh
dotnet test tests/Meridian.FSharp.Tests -c Release -p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests -c Release -p:EnableWindowsTargeting=true --filter 'FullyQualifiedName~SecurityMasterPricingServiceTests|FullyQualifiedName~SecurityMasterInstrumentPassportTests|FullyQualifiedName~DailyPortfolioPricingDeltaTests|FullyQualifiedName~WaterfallMarkSelectionTests|FullyQualifiedName~FSharpEventValidatorTests|FullyQualifiedName~BondAnalyticsMathTests|FullyQualifiedName~LoanServicingWorkflowEndpointsTests'
dotnet fsi --exec benchmarks/PricingProbe.fsx
```

The probe consumes synthetic 100,000-row inputs, warms each calculation and reports
the median of five runs and managed allocations on the calling thread. It has no
machine-dependent pass threshold.

## Project Structure

```text
src/Meridian.FSharp/
├── Domain/
│   ├── Sides.fs          # Side and AggressorSide types
│   ├── Integrity.fs      # Integrity event types
│   └── MarketEvents.fs   # Market event discriminated unions
├── Validation/
│   ├── ValidationTypes.fs    # Core validation types and operators
│   ├── ReplayAvailability.fs # Retained clocks and completed intervals
│   ├── TradeValidator.fs     # Trade validation logic
│   ├── QuoteValidator.fs     # Quote validation logic
│   └── ValidationPipeline.fs # Pipeline composition
├── Calculations/
│   ├── Spread.fs         # Bid-ask spread calculations
│   ├── Imbalance.fs      # Order book imbalance metrics
│   ├── Aggregations.fs   # VWAP, TWAP, volume analysis
│   └── Completeness.fs   # Data completeness score, session window, calibration
├── Pipeline/
│   └── Transforms.fs     # Stream transformation functions
└── Interop.fs            # C# interoperability helpers
```

---

## Domain Types

### Side and AggressorSide

```fsharp
open Meridian.FSharp.Domain.Sides

// Order book side
type Side = Buy | Sell

// Trade aggressor (who initiated the trade)
type AggressorSide = Unknown | Buyer | Seller

// Infer aggressor from trade price relative to BBO
let inferAggressor tradePrice bidPrice askPrice =
    match bidPrice, askPrice with
    | Some bid, Some ask when tradePrice >= ask -> AggressorSide.Buyer
    | Some bid, Some ask when tradePrice <= bid -> AggressorSide.Seller
    | _ -> AggressorSide.Unknown
```

### Market Events

All market events are modeled as discriminated unions, ensuring exhaustive pattern matching:

```fsharp
open Meridian.FSharp.Domain.MarketEvents

type MarketEvent =
    | Trade of TradeEvent
    | Quote of QuoteEvent
    | Depth of DepthEvent
    | OrderBook of OrderBookSnapshot
    | Bar of BarEvent
    | Integrity of IntegrityEvent
    | Heartbeat of timestamp: DateTimeOffset * source: string

// Pattern matching forces handling of all cases
let processEvent event =
    match event with
    | Trade t -> handleTrade t
    | Quote q -> handleQuote q
    | Depth d -> handleDepth d
    | OrderBook ob -> handleOrderBook ob
    | Bar b -> handleBar b
    | Integrity i -> handleIntegrity i
    | Heartbeat (ts, src) -> handleHeartbeat ts src
```

### Integrity Events

Integrity events capture data quality issues with full context:

```fsharp
open Meridian.FSharp.Domain.Integrity

type IntegrityEventType =
    | SequenceGap of expected: int64 * received: int64
    | OutOfOrder of lastSeq: int64 * receivedSeq: int64
    | NegativeSpread of bid: decimal * ask: decimal
    | BookCrossed of level: int
    | StaleQuote of staleDuration: TimeSpan
    | PriceSpike of previousPrice: decimal * currentPrice: decimal * thresholdPercent: decimal
    // ... more event types

// Create events using smart constructors
let event = IntegrityEvent.sequenceGap "AAPL" DateTimeOffset.UtcNow 100L 105L 105L None None
```

---

## Validation

### Railway-Oriented Programming

The validation system uses Result types to accumulate errors instead of throwing exceptions:

```fsharp
open Meridian.FSharp.Validation.ValidationTypes
open Meridian.FSharp.Validation.TradeValidator

// Validate a trade - accumulates all errors
let result = validateTradeDefault trade

match result with
| Ok validTrade ->
    // Process valid trade
    processValidTrade validTrade
| Error errors ->
    // Handle all validation errors
    errors |> List.iter (fun e -> log.Warning(e.Description))
```

### Validation Errors

All validation errors are typed with full context:

```fsharp
type ValidationError =
    | InvalidPrice of value: decimal * reason: string
    | InvalidQuantity of value: int64 * reason: string
    | InvalidSymbol of value: string * reason: string
    | StaleTimestamp of age: TimeSpan * maxAge: TimeSpan
    | InvalidSequence of current: int64 * last: int64
    | InvalidSpread of bid: decimal * ask: decimal
    // ...
```

### Composing Validators

Use applicative style to combine multiple validations:

```fsharp
// Validate multiple fields, accumulating all errors
let validateTrade config trade =
    let createValidatedTrade sym price qty seq =
        { trade with Symbol = sym; Price = price; Quantity = qty; SequenceNumber = seq }

    createValidatedTrade
    <!> Validate.symbol config.MaxSymbolLength trade.Symbol
    <*> Validate.price config.MaxPrice trade.Price
    <*> Validate.quantity config.MaxQuantity trade.Quantity
    <*> validateSequence config trade.SequenceNumber
```

### Validation Pipeline Builder

For more complex validation scenarios:

```fsharp
let result =
    createTradeValidator()
        .WithPriceValidation(1_000_000m)
        .WithQuantityValidation(10_000_000L)
        .WithSymbolValidation(20)
        .WithCustomValidation(myCustomValidator)
        .Validate(trade)
```

---

## Calculations

### Spread Calculations

```fsharp
open Meridian.FSharp.Calculations.Spread

// Calculate absolute spread
let spread = calculate bidPrice askPrice  // Option<decimal>

// Calculate spread in basis points
let bps = spreadBps bidPrice askPrice  // Option<decimal>

// Calculate from quote event
let quoteBps = spreadBpsFromQuote quote

// Calculate mid-price
let mid = midPrice bidPrice askPrice

// Calculate effective spread (from trade price)
let effSpread = effectiveSpread tradePrice bidPrice askPrice
```

### Imbalance Calculations

```fsharp
open Meridian.FSharp.Calculations.Imbalance

// Calculate order book imbalance (-1 to +1)
let imbalance = calculate bidQty askQty  // Option<decimal>

// Positive = buying pressure, Negative = selling pressure
let direction = getImbalanceDirection imbalance  // Option<Side>

// Calculate microprice (volume-weighted mid)
let microprice = microprice orderBook  // Option<decimal>

// Check if imbalance is significant
let isSignificant = isSignificantImbalance 0.3m imbalance  // bool
```

### Aggregation Functions

```fsharp
open Meridian.FSharp.Calculations.Aggregations

// Volume-Weighted Average Price
let vwap = vwap trades  // Option<decimal>

// Time-Weighted Average Price
let twap = twap trades  // Option<decimal>

// Volume breakdown by aggressor
let breakdown = volumeBreakdown trades
// { BuyVolume = 1000L; SellVolume = 500L; UnknownVolume = 200L; ... }

// Order Flow Imbalance (signed volume sum)
let ofi = orderFlowImbalance trades  // int64

// Create OHLCV bars
let bars = createOhlcvBars 60 trades  // 60-second bars
```

---

## Pipeline Transforms

### Filtering

```fsharp
open Meridian.FSharp.Pipeline.Transforms

// Filter by symbol
let aaplEvents = events |> filterBySymbol "AAPL"

// Filter by symbol set
let techEvents = events |> filterBySymbols (Set.ofList ["AAPL"; "MSFT"; "GOOGL"])

// Filter by time range
let todayEvents = events |> filterByTimeRange startOfDay endOfDay

// Filter by event type
let trades = events |> filterTrades
let quotes = events |> filterQuotes
```

### Transformation

```fsharp
// Enrich trades with aggressor inference
let enriched = events |> enrichWithAggressor

// Enrich quotes with calculated fields
let enrichedQuotes = quotes |> enrichQuotes
// Returns: { Quote; Spread; SpreadBps; MidPrice; Imbalance }

// Deduplicate by sequence number
let unique = events |> deduplicate
```

### Aggregation

```fsharp
// Partition by event type
let partitioned = events |> partitionByType
// { Trades; Quotes; Depth; Integrity; Other }

// Group by symbol
let bySymbol = events |> groupBySymbol
// Map<string, MarketEvent list>

// Buffer by count
let batches = events |> bufferByCount 100

// Buffer by time window
let windows = events |> bufferByTime 1000  // 1 second windows
```

### Pipeline Composition

```fsharp
// Using the pipeline builder
let result =
    TransformPipeline.create()
    |> TransformPipeline.filterSymbol "AAPL"
    |> TransformPipeline.filterTime startTime endTime
    |> TransformPipeline.validate
    |> TransformPipeline.dedupe
    |> TransformPipeline.run
    <| events

// Using the |>> operator
let result =
    events
    |>> filterBySymbol "AAPL"
    |>> validateAndFilter
    |>> deduplicate
    |> Seq.toList
```

---

## C# Interoperability

### Architecture Notes

The `Interop.fs` module provides C#-friendly wrappers and extension methods for F# types. Key design decisions:

1. **Option Conversion Helpers**: F# extension methods (marked with `[<Extension>]`) are for C# consumption only. For F# internal use, private helper functions (`toNullable`, `toNullableRef`) convert F# `Option<T>` types to C# `Nullable<T>` or null.

2. **Module Aliases**: To avoid naming conflicts between record field names and module names (e.g., a field named `Spread` and the `Spread` calculation module), the codebase uses module aliases like `SpreadCalc` and `ImbalanceCalc` in pipeline transformations.

### Using F# Types from C#

Use the C#-friendly wrappers, following the production
[`FSharpEventValidator`](../../src/Meridian.Application/Pipeline/FSharpEventValidator.cs).
Alias the nested wrapper types explicitly rather than treating the F# `Interop` module as a
C# namespace:

```csharp
using TradeEventWrapper = Meridian.FSharp.Interop.TradeEventWrapper;

// Side codes: 0 = Unknown, 1 = Buyer, 2 = Seller.
var wrapper = TradeEventWrapper.Create(
    "AAPL", 150.00m, 100L, 1, 1L, DateTimeOffset.UtcNow);
var trade = wrapper.ToFSharpEvent();
```

### Using Wrapper Classes

For a more C#-idiomatic experience, use the Interop wrappers:

```csharp
using TradeValidator = Meridian.FSharp.Interop.TradeValidator;

// Validation with C#-friendly result
var result = TradeValidator.Validate(trade);

if (result.IsSuccess)
{
    var validTrade = result.Value;
    ProcessTrade(validTrade);
}
else
{
    foreach (var error in result.Errors)
        Console.WriteLine($"Validation error: {error}");
}

// Quick validation check
bool isValid = TradeValidator.IsValid(trade);
```

### Generated C# DTOs

The [`GenerateCSharpInterop` target](../../src/Meridian.FSharp/Meridian.FSharp.fsproj) creates
`src/Meridian.FSharp/Generated/Meridian.FSharp.Interop.g.cs` only when that file is missing.
It invokes [`build/dotnet/FSharpInteropGenerator`](../../build/dotnet/FSharpInteropGenerator/Program.cs);
an ordinary rebuild does not refresh an existing generated file. The F# project packages the C#
source as content rather than compiling it into the F# assembly. Runtime callers should use the
wrappers in [`Interop.fs`](../../src/Meridian.FSharp/Interop.fs) unless they explicitly compile the
generated C# content in their own project.

### Calculation Helpers

```csharp
using SpreadCalculator = Meridian.FSharp.Interop.SpreadCalculator;
using ImbalanceCalculator = Meridian.FSharp.Interop.ImbalanceCalculator;
using AggregationFunctions = Meridian.FSharp.Interop.AggregationFunctions;
using AggressorInference = Meridian.FSharp.Interop.AggressorInference;

// Spread calculations (return Nullable<decimal>)
decimal? spread = SpreadCalculator.Calculate(bidPrice, askPrice);
decimal? spreadBps = SpreadCalculator.SpreadBps(bidPrice, askPrice);
decimal? midPrice = SpreadCalculator.MidPrice(bidPrice, askPrice);

// Imbalance calculations
decimal? imbalance = ImbalanceCalculator.Calculate(bidQty, askQty);
decimal? microprice = ImbalanceCalculator.Microprice(orderBook);

// Aggregation functions
decimal? vwap = AggregationFunctions.Vwap(trades);
long totalVolume = AggregationFunctions.TotalVolume(trades);
var breakdown = AggregationFunctions.VolumeBreakdown(trades);

// Aggressor inference
int aggressorSide = AggressorInference.InferFromQuote(tradePrice, quote);
```

### Working with F# Options

The interop wrappers explicitly convert F# `Option<T>` values to `Nullable<T>` or null for
reference types; direct F# module calls still return F# options where declared:

```csharp
using SpreadCalculator = Meridian.FSharp.Interop.SpreadCalculator;
using OptionExtensions = Meridian.FSharp.Interop.OptionExtensions;

// Option extension methods
var spread = SpreadCalculator.Calculate(bid, ask);

// Check if has value
if (spread.HasValue)
{
    Console.WriteLine($"Spread: {spread.Value}");
}

// Get value or default
decimal spreadValue = spread.GetValueOrDefault(0m);

// Convert Option<string> to string (or null)
string? symbol = OptionExtensions.ToNullableRef(fsharpSymbol);
```

---

## Testing

### Running F# Tests

```bash
# Domain and validation rules, from the repository root
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj -p:FSharpTestSlice=Domain

# Narrow to validation tests within that compiled slice
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj -p:FSharpTestSlice=Domain --filter "FullyQualifiedName~ValidationTests"

# Calculations and stream transformations
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj -p:FSharpTestSlice=MarketData
```

Use `FSharpTestSlice=Operations` for workflow kernels. Reserve `FSharpTestSlice=All` for changes
that cross slices; the [source README](../../src/Meridian.FSharp/README.md#validation) owns the
current test routing. Omitting the project path can invoke unrelated solution tests.

### Test Coverage

The F# test suite includes:

- **Domain Tests**: Side/AggressorSide conversions, event creation, pattern matching
- **Validation Tests**: Price/quantity/symbol validation, error accumulation, pipeline composition
- **Calculation Tests**: Spread, imbalance, VWAP, TWAP, OHLCV bar creation
- **Pipeline Tests**: Filtering, transformation, aggregation, pipeline composition

---

## Migration Guide

### From C# Validation to F# Validation

**Before (C# with exceptions):**

```csharp
public Trade ValidateTrade(Trade trade)
{
    if (trade.Price <= 0)
        throw new ArgumentException("Price must be positive");
    if (string.IsNullOrEmpty(trade.Symbol))
        throw new ArgumentException("Symbol required");
    return trade;
}
```

**After (F# with Railway-Oriented Programming):**

```fsharp
let validateTrade trade =
    let create sym price = { trade with Symbol = sym; Price = price }
    create
    <!> Validate.symbolDefault trade.Symbol
    <*> Validate.priceDefault trade.Price
```

### From C# Domain Models to F# Discriminated Unions

**Before (C# with inheritance):**

```csharp
public abstract class MarketEvent { }
public class TradeEvent : MarketEvent { }
public class QuoteEvent : MarketEvent { }
// Missing case handling possible at runtime
```

**After (F# with exhaustive pattern matching):**

```fsharp
type MarketEvent =
    | Trade of TradeEvent
    | Quote of QuoteEvent
// Compiler enforces handling all cases
```

---

## Performance Considerations

1. **Immutability**: F# types are immutable by default, enabling thread-safe sharing
2. **Tail Recursion**: Recursive functions use tail-call optimization
3. **Lazy Evaluation**: Use `Seq` for lazy processing of large datasets
4. **Struct Records**: Use `[<Struct>]` for small value types to avoid allocation

```fsharp
// Use struct for small, frequently-created types
[<Struct>]
type PriceLevel = { Price: decimal; Quantity: int64 }

// Use lazy sequences for large data
let processLargeFile path =
    File.ReadLines(path)
    |> Seq.map parseLine
    |> Seq.filter isValid
    |> Seq.take 1000
```

---

## References

- [F# for Fun and Profit](https://fsharpforfunandprofit.com/) - Comprehensive F# learning resource
- [Railway-Oriented Programming](https://fsharpforfunandprofit.com/rop/) - Error handling pattern
- [Domain Modeling Made Functional](https://pragprog.com/titles/swdddf/domain-modeling-made-functional/) - F# domain modeling
- [Language strategy](../engineering/language-strategy.md) — choosing between C# and F# for a new rule

---

**Document Owner:** Architecture Team
**Review Cycle:** Quarterly
