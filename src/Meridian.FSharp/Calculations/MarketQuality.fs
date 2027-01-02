/// Session analytics use a caller-supplied [start, finish) interval and never read a clock.
module Meridian.FSharp.Calculations.MarketQuality

open System
open System.Collections.Generic
open Meridian.FSharp.Domain.MarketEvents
open Meridian.FSharp.Domain.Sides
open Meridian.FSharp.Validation

type TradeIssue =
    | Duplicate of int64
    | ConflictingSequence of int64
    | AbnormalMove of int64 * decimal
    | InvalidTrade of int64
    | InvalidSession
    | EmptySession
    | ArithmeticRange

type Session = {
    Bar: Aggregations.OhlcvBar
    TimeWeightedPrice: decimal option
    Coverage: decimal
    Issues: TradeIssue array
}

/// A missing opening mark leaves the initial gap uncovered. Never backfill it with the first trade.
[<CompiledName("AnalyzeSession")>]
let analyzeSession symbol (start: DateTimeOffset) (finish: DateTimeOffset) (openingPrice: decimal option)
                   jumpLimitBps (trades: seq<TradeEvent>) =
    if String.IsNullOrWhiteSpace symbol || finish <= start || jumpLimitBps < 0m ||
       (openingPrice |> Option.exists (fun p -> p <= 0m)) then Error InvalidSession
    else
        try
            let issues = ResizeArray<TradeIssue>()
            let seen = Dictionary<_,TradeEvent>()
            let accepted = ResizeArray<TradeEvent>()
            let mutable lastPrice = openingPrice
            let mutable lastTime = start
            let mutable weighted = 0m
            let mutable covered = 0m
            let accrue (until: DateTimeOffset) =
                match lastPrice with
                | Some p ->
                    let ticks = decimal (until-lastTime).Ticks
                    weighted <- weighted + ticks * p
                    covered <- covered + ticks
                | None -> ()
                lastTime <- until
            let ordered =
                trades
                |> Seq.filter (fun t -> t.Symbol = symbol && t.Timestamp >= start && t.Timestamp < finish)
                |> Seq.sortBy (fun t -> t.Timestamp,t.StreamId,t.Venue,t.SequenceNumber)
            let mutable conflict = None
            for t in ordered do
                let key = t.StreamId,t.Venue,t.SequenceNumber
                // Invalid rows still occupy a sequence. Check all identities
                // before calculating a bar from any of the observations.
                match seen.TryGetValue key with
                | true,old when old = t -> issues.Add(Duplicate t.SequenceNumber)
                | true,_ -> conflict <- Some (ConflictingSequence t.SequenceNumber)
                | _ ->
                    seen.Add(key,t)
                    if t.Price <= 0m || t.Quantity <= 0L then issues.Add(InvalidTrade t.SequenceNumber)
                    else accepted.Add t
            match conflict with
            | Some reason -> Error reason
            | None ->
                match Aggregations.createOhlcvBar accepted with
                | None -> Error EmptySession
                | Some bar ->
                    for t in accepted do
                        accrue t.Timestamp
                        match lastPrice with
                        | Some p ->
                            let move = abs ((t.Price - p) / p * 10000m)
                            if move > jumpLimitBps then issues.Add(AbnormalMove(t.SequenceNumber,move))
                        | None -> ()
                        lastPrice <- Some t.Price
                    accrue finish
                    let duration = decimal (finish-start).Ticks
                    Ok { Bar = bar; TimeWeightedPrice = if covered = duration then Some (weighted / duration) else None
                         Coverage = covered / duration; Issues = issues.ToArray() }
        with :? OverflowException -> Error ArithmeticRange

/// Per-window sample volatility of log returns. Annualization is deliberately explicit.
[<CompiledName("RollingVolatility")>]
let rollingVolatility window (periodsPerYear: int) (prices: decimal seq) =
    if window < 2 || periodsPerYear < 1 then invalidArg (nameof window) "Need two returns and positive frequency."
    prices
    |> Seq.pairwise
    |> Seq.map (fun (a,b) ->
        if a <= 0m || b <= 0m then invalidArg (nameof prices) "Prices must be positive."
        log (float b / float a))
    |> Seq.windowed window
    |> Seq.map (fun returns ->
        let mean = Array.average returns
        let ss = returns |> Array.sumBy (fun x -> (x - mean) * (x - mean))
        sqrt (ss * float periodsPerYear / float (window-1)))

type QuoteIssue =
    | Validation of ValidationTypes.ValidationError list
    | InsufficientSize
    | SpreadTooWide

type Liquidity = {
    Microprice: decimal
    SpreadBps: decimal
    Imbalance: decimal
    ExecutableSize: int64
}

let internal assessQuoteWithClock clock config maxBps minSize (q: QuoteEvent) =
    if maxBps < 0m || minSize <= 0L then invalidArg (nameof minSize) "Invalid liquidity thresholds."
    match QuoteValidator.validateQuoteWithClock clock config q with
    | Error errors -> Error (Validation errors)
    | Ok _ when min q.BidSize q.AskSize < minSize -> Error InsufficientSize
    | Ok _ ->
        let micro = Imbalance.micropriceFromLevels q.BidPrice q.AskPrice q.BidSize q.AskSize
        match Spread.spreadBpsFromQuote q, Imbalance.fromQuote q, micro with
        | Some bps, Some pressure, Some price when bps <= maxBps ->
            Ok { Microprice = price
                 SpreadBps = bps; Imbalance = pressure; ExecutableSize = min q.BidSize q.AskSize }
        | _ -> Error SpreadTooWide

[<CompiledName("AssessQuote")>]
let assessQuote now config maxBps minSize q =
    assessQuoteWithClock (ValidationTypes.ValidationClock.Live now) config maxBps minSize q

/// Signed round-trip spread in price units, measured against a later midpoint.
[<CompiledName("RealizedSpread")>]
let realizedSpread (trade: TradeEvent) (later: QuoteEvent) =
    if trade.Symbol <> later.Symbol || trade.Timestamp >= later.Timestamp then None
    else
        let spread = Spread.signedTradeSpread trade.Price later.BidPrice later.AskPrice
        match trade.Side with
        | AggressorSide.Buyer -> spread
        | AggressorSide.Seller -> Option.map (~-) spread
        | AggressorSide.Unknown -> None

/// Nearest-rank percentile, excluding invalid and crossed quotes.
[<CompiledName("SpreadPercentileBps")>]
let spreadPercentileBps percentile quotes =
    if percentile <= 0m || percentile > 100m then invalidArg (nameof percentile) "Expected (0,100]."
    let data = quotes |> Seq.choose Spread.spreadBpsFromQuote |> Seq.sort |> Seq.toArray
    if data.Length = 0 then None
    else Some data.[int (Decimal.Ceiling(percentile * decimal data.Length / 100m)) - 1]
