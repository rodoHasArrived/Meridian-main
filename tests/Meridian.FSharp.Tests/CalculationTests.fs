/// Unit tests for F# calculation functions.
module Meridian.FSharp.Tests.CalculationTests

open System
open Xunit
open FsUnit.Xunit
open Meridian.FSharp.Domain.MarketEvents
open Meridian.FSharp.Domain.Sides
open Meridian.FSharp.Calculations.Aggregations

// Module aliases to avoid ambiguous reference errors between Spread and Imbalance
// (both have fromQuote, fromOrderBook, calculateStatistics with same signatures)
module SpreadCalc = Meridian.FSharp.Calculations.Spread
module ImbalanceCalc = Meridian.FSharp.Calculations.Imbalance

let createTestQuote bidPrice bidSize askPrice askSize : QuoteEvent = {
    Symbol = "TEST"
    BidPrice = bidPrice
    BidSize = bidSize
    AskPrice = askPrice
    AskSize = askSize
    SequenceNumber = 1L
    Timestamp = DateTimeOffset.UtcNow
    ExchangeTimestamp = None
    StreamId = None
}

let createTestTrade price quantity side seqNum : TradeEvent = {
    Symbol = "TEST"
    Price = price
    Quantity = quantity
    Side = side
    SequenceNumber = seqNum
    Timestamp = DateTimeOffset.UtcNow
    ExchangeTimestamp = None
    StreamId = None
    Venue = None
}

let singleUseSeq items =
    let used = ref false
    seq {
        if used.Value then
            failwith "Sequence was enumerated more than once."

        used.Value <- true
        yield! items
    }

// Spread Tests

[<Fact>]
let ``calculate returns correct spread`` () =
    let spread = SpreadCalc.calculate 100.00m 100.10m
    spread |> should equal (Some 0.10m)

[<Fact>]
let ``calculate returns None for invalid prices`` () =
    SpreadCalc.calculate 0m 100.00m |> should equal None
    SpreadCalc.calculate 100.00m 0m |> should equal None
    SpreadCalc.calculate 100.10m 100.00m |> should equal None // crossed

[<Fact>]
let ``midPrice calculates correct value`` () =
    let mid = SpreadCalc.midPrice 100.00m 100.10m
    mid |> should equal (Some 100.05m)

[<Fact>]
let ``spreadBps calculates correct basis points`` () =
    let bps = SpreadCalc.spreadBps 100.00m 100.10m
    match bps with
    | Some value ->
        // 0.10 / 100.05 * 10000 ≈ 9.995
        value |> should be (greaterThan 9.9m)
        value |> should be (lessThan 10.1m)
    | None -> failwith "Expected Some value"

[<Fact>]
let ``fromQuote calculates spread from quote`` () =
    let quote = createTestQuote 99.90m 1000L 100.10m 500L
    let spread = SpreadCalc.fromQuote quote
    spread |> should equal (Some 0.20m)

[<Fact>]
let ``effectiveSpread calculates correct value`` () =
    // Trade at mid should have 0 effective spread
    let effSpread = SpreadCalc.effectiveSpread 100.05m 100.00m 100.10m
    effSpread |> should equal (Some 0.00m)

    // Trade at ask should have effective spread = quoted spread
    let effSpread2 = SpreadCalc.effectiveSpread 100.10m 100.00m 100.10m
    effSpread2 |> should equal (Some 0.10m)

[<Fact>]
let ``relativeSpread calculates percentage`` () =
    let relSpread = SpreadCalc.relativeSpread 100.00m 100.10m
    match relSpread with
    | Some value ->
        // 0.10 / 100.05 * 100 ≈ 0.0999%
        value |> should be (greaterThan 0.09m)
        value |> should be (lessThan 0.11m)
    | None -> failwith "Expected Some value"

[<Fact>]
let ``halfSpread calculates half of spread`` () =
    let half = SpreadCalc.halfSpread 100.00m 100.10m
    half |> should equal (Some 0.05m)

[<Fact>]
let ``halfSpread returns None for invalid prices`` () =
    SpreadCalc.halfSpread 0m 100.00m |> should equal None
    SpreadCalc.halfSpread 100.10m 100.00m |> should equal None // crossed

[<Fact>]
let ``midPriceFromQuote calculates mid from quote`` () =
    let quote = createTestQuote 100.00m 1000L 100.10m 500L
    let mid = SpreadCalc.midPriceFromQuote quote
    mid |> should equal (Some 100.05m)

[<Fact>]
let ``spreadBpsFromQuote calculates bps from quote`` () =
    let quote = createTestQuote 100.00m 1000L 100.10m 500L
    let bps = SpreadCalc.spreadBpsFromQuote quote
    match bps with
    | Some value ->
        // 0.10 / 100.05 * 10000 ≈ 9.995
        value |> should be (greaterThan 9.9m)
        value |> should be (lessThan 10.1m)
    | None -> failwith "Expected Some value"

[<Fact>]
let ``effectiveSpreadBps calculates effective spread in basis points`` () =
    // Trade at ask: effective spread = 0.10, mid = 100.05
    // bps = 0.10 / 100.05 * 10000 ≈ 9.995
    let effBps = SpreadCalc.effectiveSpreadBps 100.10m 100.00m 100.10m
    match effBps with
    | Some value ->
        value |> should be (greaterThan 9.9m)
        value |> should be (lessThan 10.1m)
    | None -> failwith "Expected Some value"

[<Fact>]
let ``effectiveSpreadBps at mid returns zero`` () =
    let effBps = SpreadCalc.effectiveSpreadBps 100.05m 100.00m 100.10m
    effBps |> should equal (Some 0.0m)

let createTestOrderBook bidPrice bidQty askPrice askQty : OrderBookSnapshot = {
    Symbol = "TEST"
    Bids = [ { Price = bidPrice; Quantity = bidQty; OrderCount = 1 } ]
    Asks = [ { Price = askPrice; Quantity = askQty; OrderCount = 1 } ]
    SequenceNumber = 1L
    Timestamp = DateTimeOffset.UtcNow
    StreamId = None
}

let createEmptyOrderBook () : OrderBookSnapshot = {
    Symbol = "TEST"
    Bids = []
    Asks = []
    SequenceNumber = 1L
    Timestamp = DateTimeOffset.UtcNow
    StreamId = None
}

[<Fact>]
let ``fromOrderBook calculates spread from order book`` () =
    let book = createTestOrderBook 100.00m 1000L 100.10m 500L
    let spread = SpreadCalc.fromOrderBook book
    spread |> should equal (Some 0.10m)

[<Fact>]
let ``fromOrderBook returns None for empty book`` () =
    let book = createEmptyOrderBook ()
    let spread = SpreadCalc.fromOrderBook book
    spread |> should equal None

[<Fact>]
let ``midPriceFromOrderBook calculates mid from order book`` () =
    let book = createTestOrderBook 100.00m 1000L 100.10m 500L
    let mid = SpreadCalc.midPriceFromOrderBook book
    mid |> should equal (Some 100.05m)

[<Fact>]
let ``midPriceFromOrderBook returns None for empty book`` () =
    let book = createEmptyOrderBook ()
    let mid = SpreadCalc.midPriceFromOrderBook book
    mid |> should equal None

[<Fact>]
let ``spreadBpsFromOrderBook calculates bps from order book`` () =
    let book = createTestOrderBook 100.00m 1000L 100.10m 500L
    let bps = SpreadCalc.spreadBpsFromOrderBook book
    match bps with
    | Some value ->
        value |> should be (greaterThan 9.9m)
        value |> should be (lessThan 10.1m)
    | None -> failwith "Expected Some value"

[<Fact>]
let ``spreadBpsFromOrderBook returns None for empty book`` () =
    let book = createEmptyOrderBook ()
    let bps = SpreadCalc.spreadBpsFromOrderBook book
    bps |> should equal None

[<Fact>]
let ``isSpreadAcceptable returns true when under threshold`` () =
    // Spread is ~10 bps, threshold is 20 bps
    let result = SpreadCalc.isSpreadAcceptable 20m 100.00m 100.10m
    result |> should equal true

[<Fact>]
let ``isSpreadAcceptable returns false when over threshold`` () =
    // Spread is ~10 bps, threshold is 5 bps
    let result = SpreadCalc.isSpreadAcceptable 5m 100.00m 100.10m
    result |> should equal false

[<Fact>]
let ``isSpreadAcceptable returns false for invalid prices`` () =
    let result = SpreadCalc.isSpreadAcceptable 20m 0m 100.00m
    result |> should equal false

[<Fact>]
let ``calculateStatistics returns correct stats for multiple quotes`` () =
    let quotes = [
        createTestQuote 100.00m 1000L 100.10m 500L  // spread = 0.10
        createTestQuote 100.00m 1000L 100.20m 500L  // spread = 0.20
        createTestQuote 100.00m 1000L 100.15m 500L  // spread = 0.15
    ]
    let stats = SpreadCalc.calculateStatistics quotes
    match stats with
    | Some s ->
        s.Count |> should equal 3
        s.MinSpread |> should equal 0.10m
        s.MaxSpread |> should equal 0.20m
        s.AvgSpread |> should equal 0.15m
        s.MedianSpread |> should equal 0.15m
    | None -> failwith "Expected Some stats"

[<Fact>]
let ``calculateStatistics returns None for empty list`` () =
    let stats = SpreadCalc.calculateStatistics Seq.empty
    stats |> should equal None

[<Fact>]
let ``calculateStatistics handles single quote`` () =
    let quotes = [ createTestQuote 100.00m 1000L 100.10m 500L ]
    let stats = SpreadCalc.calculateStatistics quotes
    match stats with
    | Some s ->
        s.Count |> should equal 1
        s.MinSpread |> should equal 0.10m
        s.MaxSpread |> should equal 0.10m
        s.AvgSpread |> should equal 0.10m
        s.MedianSpread |> should equal 0.10m
        s.StdDevSpread |> should equal 0m
    | None -> failwith "Expected Some stats"

// Imbalance Tests

[<Fact>]
let ``Imbalance.calculate returns correct value`` () =
    // Equal sizes = 0 imbalance
    let balanced = ImbalanceCalc.calculate 1000L 1000L
    balanced |> should equal (Some 0m)

    // All bid = +1 imbalance
    let allBid = ImbalanceCalc.calculate 1000L 0L
    allBid |> should equal (Some 1m)

    // All ask = -1 imbalance
    let allAsk = ImbalanceCalc.calculate 0L 1000L
    allAsk |> should equal (Some -1m)

[<Fact>]
let ``Imbalance.calculate with unequal sizes`` () =
    // 75% bid, 25% ask => (75-25)/(75+25) = 0.5
    let result = ImbalanceCalc.calculate 750L 250L
    result |> should equal (Some 0.5m)

[<Fact>]
let ``Imbalance.calculate returns None for zero total`` () =
    let result = ImbalanceCalc.calculate 0L 0L
    result |> should equal None

[<Fact>]
let ``Imbalance.fromQuote calculates from quote`` () =
    let quote = createTestQuote 100.00m 1000L 100.10m 500L
    let imbalance = ImbalanceCalc.fromQuote quote
    // (1000 - 500) / (1000 + 500) = 500/1500 ≈ 0.333
    match imbalance with
    | Some value ->
        value |> should be (greaterThan 0.3m)
        value |> should be (lessThan 0.4m)
    | None -> failwith "Expected Some value"

[<Fact>]
let ``getImbalanceDirection returns Buy for positive imbalance`` () =
    let direction = ImbalanceCalc.getImbalanceDirection 0.5m
    direction |> should equal (Some Side.Buy)

[<Fact>]
let ``getImbalanceDirection returns Sell for negative imbalance`` () =
    let direction = ImbalanceCalc.getImbalanceDirection -0.5m
    direction |> should equal (Some Side.Sell)

[<Fact>]
let ``getImbalanceDirection returns None for balanced`` () =
    let direction = ImbalanceCalc.getImbalanceDirection 0.05m
    direction |> should equal None

[<Fact>]
let ``isSignificantImbalance checks threshold`` () =
    ImbalanceCalc.isSignificantImbalance 0.3m 0.5m |> should equal true
    ImbalanceCalc.isSignificantImbalance 0.3m 0.2m |> should equal false

// Aggregation Tests

[<Fact>]
let ``vwap calculates correct value`` () =
    let trades = [
        createTestTrade 100.00m 100L AggressorSide.Buyer 1L
        createTestTrade 101.00m 200L AggressorSide.Buyer 2L
    ]
    // VWAP = (100*100 + 101*200) / (100 + 200) = 30200/300 = 100.666...
    let result = vwap trades
    match result with
    | Some v ->
        v |> should be (greaterThan 100.6m)
        v |> should be (lessThan 100.7m)
    | None -> failwith "Expected Some value"

[<Fact>]
let ``vwap returns None for empty list`` () =
    let result = vwap Seq.empty
    result |> should equal None

[<Fact>]
let ``totalVolume sums quantities`` () =
    let trades = [
        createTestTrade 100.00m 100L AggressorSide.Buyer 1L
        createTestTrade 101.00m 200L AggressorSide.Buyer 2L
        createTestTrade 102.00m 50L AggressorSide.Seller 3L
    ]
    let total = totalVolume trades
    total |> should equal 350L

[<Fact>]
let ``volumeBreakdown calculates correct volumes`` () =
    let trades = [
        createTestTrade 100.00m 100L AggressorSide.Buyer 1L
        createTestTrade 101.00m 200L AggressorSide.Seller 2L
        createTestTrade 102.00m 50L AggressorSide.Unknown 3L
    ]
    let breakdown = volumeBreakdown trades
    breakdown.BuyVolume |> should equal 100L
    breakdown.SellVolume |> should equal 200L
    breakdown.UnknownVolume |> should equal 50L
    breakdown.TotalVolume |> should equal 350L

[<Fact>]
let ``orderFlowImbalance calculates signed sum`` () =
    let trades = [
        createTestTrade 100.00m 100L AggressorSide.Buyer 1L
        createTestTrade 101.00m 200L AggressorSide.Seller 2L
    ]
    let ofi = orderFlowImbalance trades
    // 100 - 200 = -100
    ofi |> should equal -100L

[<Fact>]
let ``priceRange calculates high minus low`` () =
    let trades = [
        createTestTrade 100.00m 100L AggressorSide.Buyer 1L
        createTestTrade 105.00m 100L AggressorSide.Buyer 2L
        createTestTrade 102.00m 100L AggressorSide.Buyer 3L
    ]
    let range = priceRange trades
    range |> should equal (Some 5.00m)

[<Fact>]
let ``priceRange enumerates trades once`` () =
    let trades =
        [
            createTestTrade 100.00m 100L AggressorSide.Buyer 1L
            createTestTrade 105.00m 100L AggressorSide.Buyer 2L
        ]
        |> singleUseSeq

    priceRange trades |> should equal (Some 5.00m)

[<Fact>]
let ``priceReturn calculates percentage change`` () =
    let now = DateTimeOffset.UtcNow
    let trades = [
        { createTestTrade 100.00m 100L AggressorSide.Buyer 1L with Timestamp = now }
        { createTestTrade 105.00m 100L AggressorSide.Buyer 2L with Timestamp = now.AddSeconds(1.0) }
    ]
    let pctReturn = priceReturn trades
    // (105 - 100) / 100 * 100 = 5%
    pctReturn |> should equal (Some 5.00m)

[<Fact>]
let ``priceReturn uses timestamp order without sorting materialization`` () =
    let now = DateTimeOffset.UtcNow
    let trades =
        [
            { createTestTrade 105.00m 100L AggressorSide.Buyer 2L with Timestamp = now.AddSeconds(1.0) }
            { createTestTrade 100.00m 100L AggressorSide.Buyer 1L with Timestamp = now }
        ]
        |> singleUseSeq

    priceReturn trades |> should equal (Some 5.00m)

[<Fact>]
let ``tradeStatistics calculates correct stats`` () =
    let trades = [
        createTestTrade 100.00m 100L AggressorSide.Buyer 1L
        createTestTrade 101.00m 200L AggressorSide.Buyer 2L
        createTestTrade 102.00m 50L AggressorSide.Seller 3L
    ]
    let stats = tradeStatistics trades
    match stats with
    | Some s ->
        s.TradeCount |> should equal 3
        s.TotalVolume |> should equal 350L
        s.MinSize |> should equal 50L
        s.MaxSize |> should equal 200L
    | None -> failwith "Expected Some stats"

[<Fact>]
let ``tradeStatistics enumerates trades once`` () =
    let trades =
        [
            createTestTrade 100.00m 100L AggressorSide.Buyer 1L
            createTestTrade 101.00m 200L AggressorSide.Buyer 2L
            createTestTrade 102.00m 50L AggressorSide.Seller 3L
        ]
        |> singleUseSeq

    let stats = tradeStatistics trades

    match stats with
    | Some s ->
        s.TradeCount |> should equal 3
        s.TotalVolume |> should equal 350L
        s.Vwap.IsSome |> should equal true
    | None -> failwith "Expected Some stats"

[<Fact>]
let ``createOhlcvBar creates correct bar`` () =
    let now = DateTimeOffset.UtcNow
    let trades = [
        { createTestTrade 100.00m 100L AggressorSide.Buyer 1L with Timestamp = now }
        { createTestTrade 105.00m 100L AggressorSide.Buyer 2L with Timestamp = now.AddSeconds(1.0) }
        { createTestTrade 98.00m 100L AggressorSide.Seller 3L with Timestamp = now.AddSeconds(2.0) }
        { createTestTrade 102.00m 100L AggressorSide.Buyer 4L with Timestamp = now.AddSeconds(3.0) }
    ]
    let bar = createOhlcvBar trades
    match bar with
    | Some b ->
        b.Open |> should equal 100.00m
        b.High |> should equal 105.00m
        b.Low |> should equal 98.00m
        b.Close |> should equal 102.00m
        b.Volume |> should equal 400L
        b.TradeCount |> should equal 4
    | None -> failwith "Expected Some bar"

[<Fact>]
let ``createOhlcvBar enumerates trades once and preserves timestamp open close`` () =
    let now = DateTimeOffset.UtcNow
    let trades =
        [
            { createTestTrade 102.00m 100L AggressorSide.Buyer 3L with Timestamp = now.AddSeconds(2.0) }
            { createTestTrade 100.00m 100L AggressorSide.Buyer 1L with Timestamp = now }
            { createTestTrade 105.00m 100L AggressorSide.Buyer 2L with Timestamp = now.AddSeconds(1.0) }
        ]
        |> singleUseSeq

    let bar = createOhlcvBar trades

    match bar with
    | Some b ->
        b.Open |> should equal 100.00m
        b.Close |> should equal 102.00m
        b.High |> should equal 105.00m
        b.Low |> should equal 100.00m
    | None -> failwith "Expected Some bar"

[<Fact>]
let ``createOhlcvBars rejects non-positive interval`` () =
    (fun () -> createOhlcvBars 0 Seq.empty |> ignore)
    |> should throw typeof<ArgumentException>

[<Fact>]
let ``createOhlcvBars folds trades into sorted interval bars`` () =
    let now = DateTimeOffset.FromUnixTimeSeconds(1_200L)
    let trades = [
        { createTestTrade 102.00m 100L AggressorSide.Buyer 3L with Timestamp = now.AddSeconds(65.0) }
        { createTestTrade 100.00m 100L AggressorSide.Buyer 1L with Timestamp = now }
        { createTestTrade 105.00m 100L AggressorSide.Buyer 2L with Timestamp = now.AddSeconds(30.0) }
    ]

    let bars = createOhlcvBars 60 trades

    bars.Length |> should equal 2
    bars.[0].Open |> should equal 100.00m
    bars.[0].Close |> should equal 105.00m
    bars.[1].Open |> should equal 102.00m

[<Fact>]
let ``Spread statistics consume one stream once and ignore invalid pairs`` () =
    let mutable passes = 0
    let quotes = seq {
        passes <- passes + 1
        Assert.Equal(1, passes)
        yield createTestQuote 100m 1L 101m 1L
        yield createTestQuote 101m 1L 100m 1L
    }
    let stats = SpreadCalc.calculateStatistics quotes |> Option.get
    Assert.Equal(1, stats.Count)
    Assert.Equal(1m / 100.5m * 10000m, stats.AvgSpreadBps)

module Quality = Meridian.FSharp.Calculations.MarketQuality

[<Fact>]
let ``Population dispersion survives a large common spread or a tiny tick`` () =
    let stats lo hi =
        [lo;hi] |> Seq.map (fun spread -> createTestQuote 1m 1L (1m+spread) 1L)
        |> SpreadCalc.calculateStatistics |> Option.get
    let close = stats 100000000000000m 100000000000001m
    Assert.Equal(100000000000000.5m, close.AvgSpread)
    Assert.Equal(0.5m, close.StdDevSpread)
    // At this magnitude the mean rounds to a whole unit, but the distance still fits.
    Assert.Equal(0.5m, (stats (Decimal.MaxValue-3m) (Decimal.MaxValue-2m)).StdDevSpread)
    let small = stats 1e-20m 3e-20m
    Assert.Equal(2e-20m, small.AvgSpread)
    Assert.Equal(1e-20m, small.StdDevSpread)
    let wide = stats 1m (Decimal.MaxValue-1m)
    Assert.True(wide.StdDevSpread > Decimal.MaxValue / 3m)

[<Fact>]
let ``Conflicting sequence identities invalidate the session even when one copy is unusable`` () =
    let start = DateTimeOffset.UnixEpoch
    let trade = {createTestTrade 100m 5L AggressorSide.Buyer 7L with Timestamp=start; StreamId=Some "s"; Venue=Some "v"}
    let run = Quality.analyzeSession trade.Symbol start (start.AddMinutes 1.) None 100m
    for bad in [{trade with Price=0m}; {trade with Quantity= -1L}; {trade with Price=0m; Timestamp=start.AddSeconds 1.}] do
        for events in [[trade;bad];[bad;trade]] do
            match run events with
            | Error (Quality.ConflictingSequence 7L) -> ()
            | other -> failwithf "Contradictory observations produced %A" other
    let invalid = {trade with Quantity=0L}
    match run [invalid;invalid;{trade with Venue=Some "other"}] with
    | Ok session ->
        Assert.Equal(5L,session.Bar.Volume)
        Assert.Contains(Quality.InvalidTrade 7L,session.Issues)
        Assert.Contains(Quality.Duplicate 7L,session.Issues)
    | Error reason -> failwithf "%A" reason

[<Fact>]
let ``An opening mark cannot create a session without a usable trade`` () =
    let start = DateTimeOffset.UnixEpoch
    let invalid = {createTestTrade 10m 0L AggressorSide.Buyer 1L with Timestamp=start}
    let run = Quality.analyzeSession invalid.Symbol start (start.AddMinutes 1.) (Some Decimal.MaxValue) 100m
    for events in [[]; [invalid]; [invalid;invalid]] do
        match run events with
        | Error Quality.EmptySession -> ()
        | other -> failwithf "Opening mark alone produced %A" other

[<Fact>]
let ``Trade spreads exclude unusable prices and overflow without losing valid signed moves`` () =
    for execution,bid,ask in [0m,10m,11m;11m,11m,10m;Decimal.MaxValue,10m,11m] do
        Assert.True((SpreadCalc.effectiveSpread execution bid ask).IsNone)
        Assert.True((SpreadCalc.effectiveSpreadBps execution bid ask).IsNone)
    let huge = Decimal.MaxValue / 100m
    Assert.True((SpreadCalc.effectiveSpread huge 1m 2m).IsSome)
    Assert.True((SpreadCalc.effectiveSpreadBps huge 1m 2m).IsNone)
    let quote = { createTestQuote 10m 1L 11m 1L with Timestamp=DateTimeOffset.UnixEpoch.AddSeconds 1. }
    let sell price = { createTestTrade price 1L AggressorSide.Seller 1L with Timestamp=DateTimeOffset.UnixEpoch }
    Assert.True((Quality.realizedSpread (sell Decimal.MaxValue) quote).IsNone)
    Assert.Equal(Some -1m,Quality.realizedSpread (sell 11m) quote)

[<Fact>]
let ``Session uses half open boundaries deduplicates and does not backfill the opening gap`` () =
    let at = DateTimeOffset.UnixEpoch
    let trade seqNo seconds price =
        { createTestTrade price 10L AggressorSide.Buyer seqNo with Timestamp = at.AddSeconds seconds }
    let first = trade 1L 10. 100m
    let last = trade 2L 40. 102m
    let run opening events = Quality.analyzeSession first.Symbol at (at.AddSeconds 60.) opening 100m events
    let get = function Ok s -> s | Error e -> failwithf "%A" e
    let result = run (Some 98m) [last;first;first;trade 3L 60. 1000m] |> get
    Assert.Equal(20L,result.Bar.Volume)
    Assert.Equal(Some 101m,result.Bar.Vwap)
    Assert.Equal(Some (6020m/60m),result.TimeWeightedPrice)
    Assert.Equal(3,result.Issues.Length)
    let gap = run None [first;last] |> get
    Assert.Equal(50m/60m,gap.Coverage)
    Assert.True(gap.TimeWeightedPrice.IsNone)
    match run None [first;{first with Price=1m}] with
    | Error (Quality.ConflictingSequence 1L) -> ()
    | other -> failwithf "%A" other

[<Fact>]
let ``Liquidity respects size and age and microprice is bounded by the spread`` () =
    let q = createTestQuote 99m 3L 101m 1L
    let config = Meridian.FSharp.Validation.QuoteValidator.QuoteValidationConfig.createStrict()
    let test = Quality.assessQuote q.Timestamp config 200m 1L
    match test q with
    | Ok liquidity ->
        Assert.Equal(100.5m,liquidity.Microprice)
        Assert.Equal(0.5m,liquidity.Imbalance)
    | Error reason -> failwithf "%A" reason
    Assert.True(test { q with Timestamp=q.Timestamp.AddHours(-1.) } |> Result.isError)
    Assert.True(test { q with BidSize=0L } |> Result.isError)
    let buy = { createTestTrade 101m 1L AggressorSide.Buyer 1L with Timestamp=q.Timestamp.AddSeconds(-1.) }
    Assert.Equal(Some 2m,Quality.realizedSpread buy q)
    Assert.True((Quality.realizedSpread buy { q with Timestamp=buy.Timestamp }).IsNone)
    Assert.Equal(Some 200m,Quality.spreadPercentileBps 100m [q;createTestQuote 99.5m 1L 100.5m 1L])
    Assert.Equal(0.,Quality.rollingVolatility 2 252 [100m;100m;100m] |> Seq.exactlyOne)

[<Fact>]
let ``Positive volume implies bounded VWAP for generated trade prices`` () =
    let bounded (xs: int16 list) =
        let rows =
            1s::xs |> List.mapi (fun i n ->
                createTestTrade (abs (decimal n) + 1m) (int64 i + 1L) AggressorSide.Buyer (int64 i))
        let prices = rows |> List.map (fun t -> t.Price)
        match vwap rows with
        | Some p -> p >= List.min prices && p <= List.max prices
        | None -> false
    FsCheck.Check.One(FsCheck.Config.QuickThrowOnFailure.WithMaxTest(250),bounded)

[<Fact>]
let ``Extreme valid decimal spreads do not overflow the mean median or variance`` () =
    let maximum = createTestQuote 1m 1L Decimal.MaxValue 1L
    let stats = SpreadCalc.calculateStatistics [maximum;maximum] |> Option.get
    Assert.Equal(Decimal.MaxValue - 1m,stats.AvgSpread)
    Assert.Equal(stats.AvgSpread,stats.MedianSpread)
    Assert.Equal(0m,stats.StdDevSpread)
    Assert.Equal(2,stats.Count)

[<Fact>]
let ``Depth metrics reject negative sizes and stay bounded on large and tiny inputs`` () =
    let level price size : BookLevel = { Price=price; Quantity=size; OrderCount=1 }
    let large = Int64.MaxValue
    let book: OrderBookSnapshot =
        { Symbol="TEST"; SequenceNumber=1L; Timestamp=DateTimeOffset.UnixEpoch; StreamId=None
          Bids=[level 100m large; level 99m large]; Asks=[level 101m large] }
    Assert.Equal(Some (1m/3m),ImbalanceCalc.volumeWeightedImbalance book)
    Assert.Equal(Some 0m,ImbalanceCalc.fromOrderBookWeighted 1 0.5m book)
    Assert.True((ImbalanceCalc.fromOrderBookWeighted 1 1.1m book).IsNone)
    Assert.True((ImbalanceCalc.calculate -1L 3L).IsNone)
    let invalid = {book with Bids = [level 100m -1L]}
    for compute in [ImbalanceCalc.microprice;ImbalanceCalc.volumeWeightedImbalance;ImbalanceCalc.priceWeightedImbalance] do
        Assert.True((compute invalid).IsNone)
    let tiny = {book with Bids=[level 1e-28m large];Asks=[level 2e-28m large]}
    Assert.Equal(Some 0m,ImbalanceCalc.priceWeightedImbalance tiny)
    let big = Decimal.MaxValue
    Assert.Equal(Some (big - 1m),ImbalanceCalc.micropriceFromLevels (big - 2m) big large large)

[<Fact>]
let ``Rolling imbalance and single-pass moments agree with the direct definitions`` () =
    let quotes = [createTestQuote 1m 1L 2m 0L;createTestQuote 1m 0L 2m 1L;createTestQuote 1m -1L 2m 2L]
    let stats = ImbalanceCalc.calculateStatistics (singleUseSeq quotes) |> Option.get
    Assert.Equal(2,stats.Count)
    Assert.Equal(1m,stats.StdDev)
    Assert.Equal(0m,stats.Average)
    Assert.Equal(50m,stats.BuyPressurePercent)
    FsCheck.Check.One(FsCheck.Config.QuickThrowOnFailure.WithMaxTest(250),fun (n:byte) (values:int16 list) ->
        let window = int n % 10 + 1
        let data = List.map decimal values
        ImbalanceCalc.rollingAverage window data = (data |> List.windowed window |> List.map List.average))
