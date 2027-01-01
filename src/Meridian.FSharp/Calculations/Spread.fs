/// Spread calculation functions for order book analysis.
/// Pure functional implementations for bid-ask spread metrics.
module Meridian.FSharp.Calculations.Spread

open System
open Meridian.FSharp.Domain.MarketEvents

/// Calculate the absolute bid-ask spread.
/// Returns None if prices are invalid.
[<CompiledName("Calculate")>]
let calculate (bidPrice: decimal) (askPrice: decimal) : decimal option =
    if bidPrice > 0m && askPrice > 0m && askPrice > bidPrice then
        Some (askPrice - bidPrice)
    else
        None

/// Calculate the bid-ask spread from a quote event.
[<CompiledName("FromQuote")>]
let fromQuote (quote: QuoteEvent) : decimal option =
    calculate quote.BidPrice quote.AskPrice

/// Calculate the bid-ask spread from an order book snapshot.
[<CompiledName("FromOrderBook")>]
let fromOrderBook (book: OrderBookSnapshot) : decimal option =
    match book.Bids, book.Asks with
    | bid :: _, ask :: _ -> calculate bid.Price ask.Price
    | _ -> None

// Positive prices may each fit decimal while their sum does not.
let private midpoint (a: decimal) (b: decimal) =
    if a <= Decimal.MaxValue - b then (a + b) / 2m
    else a + (b - a) / 2m

/// Calculate the mid-price (midpoint of bid and ask).
[<CompiledName("MidPrice")>]
let midPrice (bidPrice: decimal) (askPrice: decimal) : decimal option =
    if bidPrice > 0m && askPrice > 0m then
        Some (midpoint bidPrice askPrice)
    else
        None

/// Calculate the mid-price from a quote event.
[<CompiledName("MidPriceFromQuote")>]
let midPriceFromQuote (quote: QuoteEvent) : decimal option =
    midPrice quote.BidPrice quote.AskPrice

/// Calculate the mid-price from an order book snapshot.
[<CompiledName("MidPriceFromOrderBook")>]
let midPriceFromOrderBook (book: OrderBookSnapshot) : decimal option =
    match book.Bids, book.Asks with
    | bid :: _, ask :: _ -> midPrice bid.Price ask.Price
    | _ -> None

/// Calculate spread in basis points (1 bp = 0.01%).
/// Spread in bps = (ask - bid) / mid * 10000
[<CompiledName("SpreadBps")>]
let spreadBps (bidPrice: decimal) (askPrice: decimal) : decimal option =
    match midPrice bidPrice askPrice, calculate bidPrice askPrice with
    | Some mid, Some spread when mid > 0m ->
        Some (spread / mid * 10000m)
    | _ -> None

/// Calculate spread in basis points from a quote event.
[<CompiledName("SpreadBpsFromQuote")>]
let spreadBpsFromQuote (quote: QuoteEvent) : decimal option =
    spreadBps quote.BidPrice quote.AskPrice

/// Calculate spread in basis points from an order book snapshot.
[<CompiledName("SpreadBpsFromOrderBook")>]
let spreadBpsFromOrderBook (book: OrderBookSnapshot) : decimal option =
    match book.Bids, book.Asks with
    | bid :: _, ask :: _ -> spreadBps bid.Price ask.Price
    | _ -> None

/// Calculate the relative spread (spread as percentage of mid).
[<CompiledName("RelativeSpread")>]
let relativeSpread (bidPrice: decimal) (askPrice: decimal) : decimal option =
    match midPrice bidPrice askPrice, calculate bidPrice askPrice with
    | Some mid, Some spread when mid > 0m ->
        Some (spread / mid * 100m)
    | _ -> None

/// Twice the signed distance to the midpoint. A crossed or locked book cannot
/// support a spread. The distance may fit decimal even when doubling it does not.
let internal signedTradeSpread (tradePrice: decimal) (bidPrice: decimal) (askPrice: decimal) =
    if tradePrice <= 0m || bidPrice <= 0m || askPrice <= bidPrice then None
    else
        try Some (2m * (tradePrice - midpoint bidPrice askPrice))
        with :? OverflowException -> None

/// Calculate effective spread from trade price and mid-price.
/// Effective spread = 2 * |trade price - mid price|
[<CompiledName("EffectiveSpread")>]
let effectiveSpread (tradePrice: decimal) (bidPrice: decimal) (askPrice: decimal) : decimal option =
    signedTradeSpread tradePrice bidPrice askPrice |> Option.map abs

/// Calculate effective spread in basis points.
[<CompiledName("EffectiveSpreadBps")>]
let effectiveSpreadBps (tradePrice: decimal) (bidPrice: decimal) (askPrice: decimal) : decimal option =
    effectiveSpread tradePrice bidPrice askPrice |> Option.bind (fun spread ->
        try Some (spread / midpoint bidPrice askPrice * 10000m)
        with :? OverflowException -> None)

/// Calculate quoted half-spread (half of bid-ask spread).
[<CompiledName("HalfSpread")>]
let halfSpread (bidPrice: decimal) (askPrice: decimal) : decimal option =
    calculate bidPrice askPrice
    |> Option.map (fun s -> s / 2m)

/// Spread statistics for a collection of quotes.
type SpreadStatistics = {
    /// Minimum spread observed
    MinSpread: decimal
    /// Maximum spread observed
    MaxSpread: decimal
    /// Average spread
    AvgSpread: decimal
    /// Median spread
    MedianSpread: decimal
    /// Spread standard deviation
    StdDevSpread: decimal
    /// Average spread in basis points
    AvgSpreadBps: decimal
    /// Number of observations
    Count: int
}

// Center before scaling. Two prices a tick apart can have an enormous common
// component, and squaring their ratio to that component can round to zero.
let private moments (sorted: ResizeArray<decimal>) =
    let lo,hi = sorted.[0],sorted.[sorted.Count-1]
    let span = hi - lo
    if span = 0m then lo,0m
    else
        let count = decimal sorted.Count
        // Preserve the ordinary decimal mean when the sum fits. The scaled
        // offsets always lie in [0,1], including for sub-cent and very wide books.
        let canSum = hi <= Decimal.MaxValue / (count + 1m)
        let mutable sum,offsetSum = 0m,0m
        for value in sorted do
            if canSum then sum <- sum + value
            offsetSum <- offsetSum + (value - lo) / span
        let center = offsetSum / count
        let mean = if canSum then sum / count else lo + center * span
        let mutable squares = 0m
        for value in sorted do
            let difference = (value - lo) / span - center
            squares <- squares + difference * difference
        mean,decimal (sqrt (float (squares / count))) * span

/// Calculate spread statistics from a sequence of quotes.
[<CompiledName("CalculateStatistics")>]
let calculateStatistics (quotes: QuoteEvent seq) : SpreadStatistics option =
    // A live feed may only be enumerable once. Retain only spreads for the median.
    let spreads = ResizeArray<decimal>()
    let mutable totalBps = 0m
    for quote in quotes do
        let bid,ask = quote.BidPrice,quote.AskPrice
        if bid > 0m && ask > bid then
            let spread = ask - bid
            spreads.Add spread
            totalBps <- totalBps + spread / midpoint bid ask * 10000m

    if spreads.Count = 0 then None
    else
        spreads.Sort()
        let count = spreads.Count
        let mean,standardDeviation = moments spreads
        let median =
            if count % 2 = 0 then
                midpoint spreads.[count / 2 - 1] spreads.[count / 2]
            else spreads.[count / 2]

        Some {
            MinSpread = spreads.[0]
            MaxSpread = spreads.[count - 1]
            AvgSpread = mean
            MedianSpread = median
            StdDevSpread = standardDeviation
            AvgSpreadBps = totalBps / decimal count
            Count = count
        }

/// Check if spread is within acceptable bounds.
[<CompiledName("IsSpreadAcceptable")>]
let isSpreadAcceptable (maxSpreadBps: decimal) (bidPrice: decimal) (askPrice: decimal) : bool =
    match spreadBps bidPrice askPrice with
    | Some bps -> bps <= maxSpreadBps
    | None -> false
