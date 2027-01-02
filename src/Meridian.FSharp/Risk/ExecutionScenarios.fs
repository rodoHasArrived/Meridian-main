/// Deterministic quote-driven execution and portfolio stress. Prices are in one reporting
/// currency. Scenario results are advisory and cannot promote an order or approve a NAV.
module Meridian.FSharp.Risk.ExecutionScenarios

open System
open Meridian.FSharp.Domain.MarketEvents
open Meridian.FSharp.Calculations
open Meridian.FSharp.Validation.QuoteValidator
open Meridian.FSharp.Pricing
open Meridian.FSharp.Pricing.PriceSelection

[<Measure>] type Bps
[<Measure>] type Units
[<Measure>] type Money

type CostPolicy = {
    Version: string
    Slippage: decimal<Bps>
    Commission: decimal<Money/Units>
    MaxSpread: decimal<Bps>
    Participation: decimal
    MaxAge: TimeSpan
}

type Refusal =
    | InvalidPolicy
    | WrongSymbol
    | InvalidQuantity
    | UnusableQuote of MarketQuality.QuoteIssue
    | InsufficientLiquidity
    | InvalidExecutionPrice
    | NumericRange

type Fill = {
    PolicyVersion: string
    ObservedAt: DateTimeOffset
    SignedQuantity: decimal<Units>
    ExecutionPrice: decimal<Money/Units>
    CashChange: decimal<Money>
    Commission: decimal<Money>
    Shortfall: decimal<Money>
}

/// All-or-none simulation at the crossing side. No fills beyond demonstrated depth.
[<CompiledName("SimulateFill")>]
let simulateFill asOf symbol (quantity: decimal<Units>) (policy: CostPolicy) (quote: QuoteEvent) =
    if String.IsNullOrWhiteSpace policy.Version || policy.MaxAge < TimeSpan.Zero ||
       policy.Participation <= 0m || policy.Participation > 1m || policy.Commission < 0m<_> ||
       policy.Slippage < 0m<_> || policy.MaxSpread < 0m<_> then Error InvalidPolicy
    elif quote.Symbol <> symbol then Error WrongSymbol
    elif quantity = 0m<_> then Error InvalidQuantity
    elif quote.Timestamp > asOf then
        // No live clock-skew allowance in a historical simulation.
        Error (UnusableQuote (MarketQuality.Validation [
            Meridian.FSharp.Validation.ValidationTypes.ValidationError.FutureTimestamp(quote.Timestamp,asOf) ]))
    else
        let config = { QuoteValidationConfig.createDefault() with MaxTimestampAge = policy.MaxAge }
        match MarketQuality.assessQuote asOf config (decimal policy.MaxSpread) 1L quote with
        | Error issue -> Error (UnusableQuote issue)
        | Ok _ ->
            try
                let buy = quantity > 0m<_>
                let depth = if buy then quote.AskSize else quote.BidSize
                let touch = if buy then quote.AskPrice else quote.BidPrice
                let slip = policy.Slippage / 10000m<Bps>
                let price = touch * (if buy then 1m + slip else 1m - slip) * 1m<Money/Units>
                if abs (decimal quantity) > decimal depth * policy.Participation then Error InsufficientLiquidity
                elif price <= 0m<_> then Error InvalidExecutionPrice
                else
                    let fees = abs quantity * policy.Commission
                    let mid = (quote.BidPrice + quote.AskPrice) / 2m * 1m<Money/Units>
                    Ok { PolicyVersion = policy.Version; ObservedAt = quote.Timestamp; SignedQuantity = quantity
                         ExecutionPrice = price; CashChange = -quantity * price - fees; Commission = fees
                         Shortfall = quantity * (price - mid) + fees }
            with :? OverflowException -> Error NumericRange

type Exposure =
    | Equity of unitPrice:decimal
    | Bond of BondTerms
    | EuropeanOption of OptionSpec

type Shock = {
    UnderlyingReturn: decimal
    RateMove: decimal<Bps>
    SpreadMove: decimal<Bps>
    VolatilityChange: double
    YearsElapsed: double
}

type Holding = {
    Key: string
    Symbol: string
    Exposure: Exposure
    SignedUnits: decimal
    Multiplier: decimal
    DailyVolume: decimal
    ExitCost: decimal<Bps>
}

type ScenarioLine = {
    Key: string
    Symbol: string
    Initial: decimal
    Stressed: decimal
    ExitCost: decimal
    DaysToExit: decimal
}

type Scenario = {
    Lines: ScenarioLine array
    GrossExposure: decimal
    NetExposure: decimal
    LargestSymbolWeight: decimal
    MarketChange: decimal
    LiquidationChange: decimal
    Breaches: string array
}

type Limits = {
    Participation: decimal
    MaxDaysToExit: decimal
    MaxSymbolWeight: decimal
    MaxLoss: decimal
}

let private reprice shock = function
    | Equity price ->
        if price <= 0m then invalidArg (nameof price) "Missing positive price."
        price, price * (1m + shock.UnderlyingReturn)
    | Bond terms ->
        let result = FixedIncome.Revalue(terms,decimal shock.RateMove,decimal shock.SpreadMove)
        result.Baseline.DirtyPrice,result.Stressed.DirtyPrice
    | EuropeanOption spec ->
        // A horizon beyond expiry needs settlement and reinvestment instructions.
        if shock.YearsElapsed > spec.Years then invalidArg (nameof shock) "Horizon exceeds option maturity."
        let move: HoldingMove =
            { PriceReturn=shock.UnderlyingReturn; VolatilityChange=shock.VolatilityChange
              RateBps=decimal shock.RateMove; YearsLater=shock.YearsElapsed }
        let changed = HoldingScenarios.changedTerms spec 0 move
        decimal (BlackScholes.european spec).Price,decimal (BlackScholes.european changed).Price

/// Exit horizons aggregate same-symbol lots before consuming the volume budget.
/// A rejected holding invalidates the entire result, preventing partial risk totals.
[<CompiledName("Stress")>]
let stress (limits: Limits) (shock: Shock) (holdings: Holding array) =
    if limits.Participation <= 0m || limits.Participation > 1m || limits.MaxDaysToExit < 0m ||
       limits.MaxLoss < 0m || limits.MaxSymbolWeight < 0m || limits.MaxSymbolWeight > 1m ||
       shock.UnderlyingReturn < -1m || shock.YearsElapsed < 0. ||
       not (Double.IsFinite shock.YearsElapsed && Double.IsFinite shock.VolatilityChange) then Error "InvalidScenario"
    elif isNull holdings || Array.isEmpty holdings ||
         holdings |> Array.exists (fun h -> String.IsNullOrWhiteSpace h.Key || String.IsNullOrWhiteSpace h.Symbol ||
                                             h.SignedUnits = 0m || h.Multiplier <= 0m || h.DailyVolume <= 0m || h.ExitCost < 0m<_>) then
        Error "InvalidHolding"
    elif (holdings |> Array.distinctBy (fun h -> h.Key.Trim())).Length <> holdings.Length then Error "DuplicateHolding"
    else
        try
            let rows =
                holdings |> Array.groupBy (fun h -> h.Symbol.Trim().ToUpperInvariant())
                |> Array.collect (fun (symbol,group) ->
                    let volume = group.[0].DailyVolume
                    if group |> Array.exists (fun h -> h.DailyVolume <> volume) then invalidArg "volume" "Conflicting volume."
                    let days = Decimal.Ceiling((group |> Array.sumBy (fun h -> abs h.SignedUnits)) / (volume * limits.Participation))
                    group |> Array.map (fun h ->
                        let before,after = reprice shock h.Exposure
                        let scale = h.SignedUnits * h.Multiplier
                        { Key = h.Key; Symbol = symbol; Initial = before * scale; Stressed = after * scale
                          ExitCost = abs (after * scale) * (h.ExitCost / 10000m<Bps>); DaysToExit = days }))
                |> Array.sortBy _.Key
            let gross = rows |> Array.sumBy (fun r -> abs r.Initial)
            let net = rows |> Array.sumBy _.Initial
            let largest =
                if gross = 0m then 0m
                else rows |> Array.groupBy _.Symbol |> Array.map (snd >> Array.sumBy (fun r -> abs r.Initial)) |> Array.max
                     |> fun n -> n / gross
            let change = (rows |> Array.sumBy _.Stressed) - net
            let liquidation = change - (rows |> Array.sumBy _.ExitCost)
            Ok { Lines = rows; GrossExposure = gross; NetExposure = net; LargestSymbolWeight = largest
                 MarketChange = change; LiquidationChange = liquidation
                 Breaches = [| if largest > limits.MaxSymbolWeight then "Concentration"
                               if liquidation < -limits.MaxLoss then "Loss"
                               if rows |> Array.exists (fun r -> r.DaysToExit > limits.MaxDaysToExit) then "Liquidity" |] }
        with
        | :? ArithmeticException -> Error "NumericRange"
        | :? ArgumentException -> Error "InvalidModelInputs"

/// Supplemental gate for consumers requiring independent reference evidence.
/// An advisory decision must never override an existing rejection.
[<CompiledName("AssessReference")>]
let assessReference (decision: Selection) =
    match decision.Decision with
    | Unavailable | Rejected -> RiskTypes.Reject "UnmeasurableReference"
    | RequiresReview when decision.IsStale || decision.Selected.Price <= 0m -> RiskTypes.Reject "UnusableReference"
    | RequiresReview -> RiskTypes.Escalate "ReviewReferenceEvidence"
    | Accepted -> RiskTypes.Approve
