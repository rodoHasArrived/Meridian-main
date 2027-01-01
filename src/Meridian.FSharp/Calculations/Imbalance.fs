/// Order book imbalance calculations.
/// Measures the relative pressure between bid and ask sides.
module Meridian.FSharp.Calculations.Imbalance

open System
open Meridian.FSharp.Domain.MarketEvents
open Meridian.FSharp.Domain.Sides

/// Calculate order book imbalance from bid and ask quantities.
/// Returns a value between -1 and +1:
/// - Positive values indicate buying pressure (more bid volume)
/// - Negative values indicate selling pressure (more ask volume)
/// - Zero indicates balanced book
[<CompiledName("Calculate")>]
let calculate (bidQuantity: int64) (askQuantity: int64) : decimal option =
    let bidQty = decimal bidQuantity
    let askQty = decimal askQuantity
    let total = bidQty + askQty

    if bidQuantity >= 0L && askQuantity >= 0L && total > 0m then
        Some ((bidQty - askQty) / total)
    else
        None

/// Calculate imbalance from a quote event (using top-of-book sizes).
[<CompiledName("FromQuote")>]
let fromQuote (quote: QuoteEvent) : decimal option =
    calculate quote.BidSize quote.AskSize

/// Calculate imbalance from an order book snapshot (using top levels).
[<CompiledName("FromOrderBook")>]
let fromOrderBook (book: OrderBookSnapshot) : decimal option =
    match book.Bids, book.Asks with
    | bid :: _, ask :: _ -> calculate bid.Quantity ask.Quantity
    | _ -> None

let private ratio bid ask =
    if bid < 0m || ask < 0m || bid + ask = 0m then None
    else Some ((bid - ask) / (bid + ask))

/// Weight levels in order, applying the decay at each step. Accumulate in decimal
/// because a side can exceed Int64.MaxValue even though each level fits.
[<CompiledName("FromOrderBookWeighted")>]
let fromOrderBookWeighted (levels: int) (decayFactor: decimal) (book: OrderBookSnapshot) =
    let rec amount remaining weight total (side: BookLevel list) =
        match side with
        | [] -> total
        | _ when remaining = 0 -> total
        | level :: _ when level.Quantity < 0L -> -1m
        | level :: rest ->
            amount (remaining-1) (weight * decayFactor) (total + decimal level.Quantity * weight) rest
    if levels <= 0 || decayFactor < 0m || decayFactor > 1m then None
    else ratio (amount levels 1m 0m book.Bids) (amount levels 1m 0m book.Asks)

/// Calculate volume-weighted imbalance across all levels.
[<CompiledName("VolumeWeightedImbalance")>]
let volumeWeightedImbalance book = fromOrderBookWeighted Int32.MaxValue 1m book

/// Weight by inverse distance from the midpoint. Scaling all weights by the
/// half-spread preserves their ratios without multiplying sizes by a huge reciprocal.
[<CompiledName("PriceWeightedImbalance")>]
let priceWeightedImbalance (book: OrderBookSnapshot) =
    match book.Bids,book.Asks with
    | bid :: _,ask :: _ when bid.Price > 0m && bid.Price < ask.Price ->
        let spread = ask.Price - bid.Price
        let rec amount isBid total (side: BookLevel list) =
            match side with
            | [] -> total
            | level :: _ when level.Price <= 0m || level.Quantity < 0L -> -1m
            | level :: rest ->
                let edge = if isBid then bid.Price - level.Price else level.Price - ask.Price
                if edge < 0m then -1m
                else
                    // Express distance as two positive ratios to keep decimal-range
                    // bounds even for a one-tick spread or a very distant level.
                    let weight =
                        if edge = 0m then 1m
                        elif edge <= spread then 1m / (1m + 2m * (edge / spread))
                        else
                            let relative = spread / edge
                            relative / (relative + 2m)
                    amount isBid (total + decimal level.Quantity * weight) rest
        ratio (amount true 0m book.Bids) (amount false 0m book.Asks)
    | _ -> None

/// Interpolate within the spread to avoid price-times-size overflow.
[<CompiledName("MicropriceFromLevels")>]
let micropriceFromLevels bid ask (bidSize: int64) (askSize: int64) =
    let total = decimal bidSize + decimal askSize
    if bid <= 0m || ask <= bid || bidSize < 0L || askSize < 0L || total = 0m then None
    else Some (bid + (ask - bid) * (decimal bidSize / total))

[<CompiledName("Microprice")>]
let microprice (book: OrderBookSnapshot) =
    match book.Bids, book.Asks with
    | bid :: _, ask :: _ -> micropriceFromLevels bid.Price ask.Price bid.Quantity ask.Quantity
    | _ -> None

/// Calculate the imbalance direction.
[<CompiledName("GetImbalanceDirection")>]
let getImbalanceDirection (imbalance: decimal) : Side option =
    if imbalance > 0.1m then Some Side.Buy
    elif imbalance < -0.1m then Some Side.Sell
    else None

/// Imbalance signal strength (0 to 1).
[<CompiledName("SignalStrength")>]
let signalStrength (imbalance: decimal) : decimal =
    abs imbalance

/// Check if imbalance exceeds a threshold.
[<CompiledName("IsSignificantImbalance")>]
let isSignificantImbalance (threshold: decimal) (imbalance: decimal) : bool =
    abs imbalance >= threshold

/// Imbalance statistics over a time period.
type ImbalanceStatistics = {
    /// Average imbalance
    Average: decimal
    /// Imbalance standard deviation
    StdDev: decimal
    /// Percentage of time with buy pressure
    BuyPressurePercent: decimal
    /// Percentage of time with sell pressure
    SellPressurePercent: decimal
    /// Maximum buy pressure observed
    MaxBuyPressure: decimal
    /// Maximum sell pressure observed
    MaxSellPressure: decimal
    /// Number of observations
    Count: int
}

/// Calculate imbalance statistics from a sequence of quotes.
[<CompiledName("CalculateStatistics")>]
let calculateStatistics (quotes: QuoteEvent seq) : ImbalanceStatistics option =
    let mutable count,buys,sells = 0,0,0
    let mutable average,m2,high,low = 0m,0m,-1m,1m
    for quote in quotes do
        match fromQuote quote with
        | None -> ()
        | Some pressure ->
            count <- count + 1
            if pressure > 0.1m then buys <- buys + 1
            if pressure < -0.1m then sells <- sells + 1
            high <- max high pressure
            low <- min low pressure
            let delta = pressure - average
            average <- average + delta / decimal count
            m2 <- m2 + delta * (pressure - average)
    if count = 0 then None
    else
        Some {
            Average = average
            StdDev = decimal (sqrt (float (max 0m m2 / decimal count)))
            BuyPressurePercent = decimal buys / decimal count * 100m
            SellPressurePercent = decimal sells / decimal count * 100m
            MaxBuyPressure = high
            MaxSellPressure = low
            Count = count
        }

/// Use two cursors over the same immutable list so rolling means take linear time.
[<CompiledName("RollingAverage")>]
let rollingAverage (window: int) (imbalances: decimal list) : decimal list =
    if window <= 0 then []
    else
        let mutable trailing = imbalances
        let mutable count,total = 0,0m
        [ for value in imbalances do
            total <- total + value
            count <- count + 1
            if count >= window then
                yield total / decimal window
                total <- total - trailing.Head
                trailing <- trailing.Tail ]
