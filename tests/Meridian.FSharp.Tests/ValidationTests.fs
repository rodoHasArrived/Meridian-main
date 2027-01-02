/// Unit tests for F# validation logic.
module Meridian.FSharp.Tests.ValidationTests

open System
open Xunit
open FsUnit.Xunit
open Meridian.FSharp.Domain.MarketEvents
open Meridian.FSharp.Domain.Sides
open Meridian.FSharp.Validation.ValidationTypes
open Meridian.FSharp.Validation.TradeValidator
open Meridian.FSharp.Validation.QuoteValidator

let createValidTrade () : TradeEvent = {
    Symbol = "AAPL"
    Price = 150.00m
    Quantity = 100L
    Side = AggressorSide.Buyer
    SequenceNumber = 1L
    Timestamp = DateTimeOffset.UtcNow
    ExchangeTimestamp = None
    StreamId = None
    Venue = None
}

let createValidQuote () : QuoteEvent = {
    Symbol = "AAPL"
    BidPrice = 149.95m
    BidSize = 1000L
    AskPrice = 150.05m
    AskSize = 500L
    SequenceNumber = 1L
    Timestamp = DateTimeOffset.UtcNow
    ExchangeTimestamp = None
    StreamId = None
}

[<Fact>]
let ``Validate.price accepts valid positive price`` () =
    let result = Validate.priceDefault 100.00m
    match result with
    | Ok value -> value |> should equal 100.00m
    | Error _ -> failwith "Expected Ok result"

[<Fact>]
let ``Validate.price rejects zero price`` () =
    let result = Validate.priceDefault 0m
    match result with
    | Error [ValidationError.InvalidPrice _] -> ()
    | _ -> failwith "Expected InvalidPrice error"

[<Fact>]
let ``Validate.price rejects negative price`` () =
    let result = Validate.priceDefault -10.00m
    match result with
    | Error [ValidationError.InvalidPrice _] -> ()
    | _ -> failwith "Expected InvalidPrice error"

[<Fact>]
let ``Validate.price rejects price above maximum`` () =
    let result = Validate.price 1000m 2000m
    match result with
    | Error [ValidationError.InvalidPrice (value, _)] ->
        value |> should equal 2000m
    | _ -> failwith "Expected InvalidPrice error"

[<Fact>]
let ``Validate.quantity accepts valid quantity`` () =
    let result = Validate.quantityDefault 100L
    match result with
    | Ok value -> value |> should equal 100L
    | Error _ -> failwith "Expected Ok result"

[<Fact>]
let ``Validate.quantity rejects negative quantity`` () =
    let result = Validate.quantityDefault -1L
    match result with
    | Error [ValidationError.InvalidQuantity _] -> ()
    | _ -> failwith "Expected InvalidQuantity error"

[<Fact>]
let ``Validate.symbol accepts valid symbol`` () =
    let result = Validate.symbolDefault "AAPL"
    match result with
    | Ok value -> value |> should equal "AAPL"
    | Error _ -> failwith "Expected Ok result"

[<Fact>]
let ``Validate.symbol rejects empty symbol`` () =
    let result = Validate.symbolDefault ""
    match result with
    | Error [ValidationError.InvalidSymbol _] -> ()
    | _ -> failwith "Expected InvalidSymbol error"

[<Fact>]
let ``Validate.symbol rejects symbol exceeding max length`` () =
    let result = Validate.symbol 5 "TOOLONGSYMBOL"
    match result with
    | Error [ValidationError.InvalidSymbol _] -> ()
    | _ -> failwith "Expected InvalidSymbol error"

[<Fact>]
let ``Validate.spread accepts positive spread`` () =
    let result = Validate.spread 100.00m 100.10m
    match result with
    | Ok (bid, ask) ->
        bid |> should equal 100.00m
        ask |> should equal 100.10m
    | Error _ -> failwith "Expected Ok result"

[<Fact>]
let ``Validate.spread rejects crossed quotes`` () =
    let result = Validate.spread 100.10m 100.00m
    match result with
    | Error [ValidationError.InvalidSpread _] -> ()
    | _ -> failwith "Expected InvalidSpread error"

[<Fact>]
let ``Validate.spread rejects equal bid/ask`` () =
    let result = Validate.spread 100.00m 100.00m
    match result with
    | Error [ValidationError.InvalidSpread _] -> ()
    | _ -> failwith "Expected InvalidSpread error"

[<Fact>]
let ``validateTrade succeeds for valid trade`` () =
    let trade = createValidTrade()
    let result = validateTradeDefault trade
    match result with
    | Ok validated ->
        validated.Symbol |> should equal "AAPL"
        validated.Price |> should equal 150.00m
    | Error _ -> failwith "Expected valid trade"

[<Fact>]
let ``validateTrade fails with invalid price`` () =
    let trade = { createValidTrade() with Price = -10.00m }
    let result = validateTradeDefault trade
    match result with
    | Error errors ->
        errors |> should not' (be Empty)
    | Ok _ -> failwith "Expected validation failure"

[<Fact>]
let ``validateTrade accumulates multiple errors`` () =
    let trade = {
        createValidTrade() with
            Price = -10.00m
            Quantity = -5L
            Symbol = ""
    }
    let result = validateTradeDefault trade
    match result with
    | Error errors ->
        errors.Length |> should be (greaterThanOrEqualTo 2)
    | Ok _ -> failwith "Expected validation failure"

[<Fact>]
let ``isValidTrade returns true for valid trade`` () =
    let trade = createValidTrade()
    isValidTrade trade |> should equal true

[<Fact>]
let ``isValidTrade returns false for invalid trade`` () =
    let trade = { createValidTrade() with Price = 0m }
    isValidTrade trade |> should equal false

[<Fact>]
let ``validateQuote succeeds for valid quote`` () =
    let quote = createValidQuote()
    let result = validateQuoteDefault quote
    match result with
    | Ok validated ->
        validated.Symbol |> should equal "AAPL"
        validated.BidPrice |> should equal 149.95m
    | Error _ -> failwith "Expected valid quote"

[<Fact>]
let ``validateQuote fails for crossed quotes`` () =
    let quote = { createValidQuote() with BidPrice = 150.10m; AskPrice = 150.00m }
    let result = validateQuoteDefault quote
    match result with
    | Error errors ->
        errors |> should not' (be Empty)
    | Ok _ -> failwith "Expected validation failure for crossed quotes"

[<Fact>]
let ``hasValidSpread returns true for valid spread`` () =
    let quote = createValidQuote()
    hasValidSpread quote |> should equal true

[<Fact>]
let ``hasValidSpread returns false for crossed spread`` () =
    let quote = { createValidQuote() with BidPrice = 150.10m; AskPrice = 150.00m }
    hasValidSpread quote |> should equal false

[<Fact>]
let ``getSpread calculates correct spread`` () =
    let quote = createValidQuote()
    let spread = getSpread quote
    spread |> should equal (Some 0.10m)

[<Fact>]
let ``getMidPrice calculates correct mid-price`` () =
    let quote = createValidQuote()
    let mid = getMidPrice quote
    mid |> should equal (Some 150.00m)

[<Fact>]
let ``TradeValidationConfig.createRealTime creates strict config`` () =
    let config = TradeValidationConfig.createRealTime 100L
    config.MaxTimestampAge.TotalSeconds |> should be (lessThan 10.0)
    config.LastSequenceNumber |> should equal (Some 100L)

[<Fact>]
let ``TradeValidationConfig.createHistorical creates lenient config`` () =
    let config = TradeValidationConfig.createHistorical()
    config.MaxTimestampAge.TotalDays |> should be (greaterThan 365.0)
    config.LastSequenceNumber |> should equal None

[<Fact>]
let ``Real time age limits and clock skew are inclusive and replayable`` () =
    let now = DateTimeOffset.UnixEpoch
    for ticks, valid in [ -50000001L,false; -50000000L,true; 0L,true; 10000000L,true; 10000001L,false ] do
        let ts = now.AddTicks ticks
        let trade = { createValidTrade() with Timestamp = ts }
        let quote = { createValidQuote() with Timestamp = ts }
        validateTradeAt now (TradeValidationConfig.createRealTime 0L) trade |> Result.isOk |> should equal valid
        validateQuoteAt now (QuoteValidationConfig.createStrict()) quote |> Result.isOk |> should equal valid
    let bad = { createValidQuote() with BidPrice = -1m; Timestamp = now.AddDays(-1.) }
    match validateQuoteAt now (QuoteValidationConfig.createDefault()) bad with
    | Error errors ->
        Assert.True(errors.Length >= 2)
        Assert.Contains(ValidationError.StaleTimestamp(TimeSpan.FromDays 1., TimeSpan.FromMinutes 5.), errors)
    | _ -> failwith "Invalid and stale quote passed"

[<Fact>]
let ``Archived batches use one explicit cutoff and retain all failures in order`` () =
    let now = DateTimeOffset.UnixEpoch
    let trade = { createValidTrade() with Timestamp=now }
    let stale = { trade with Timestamp=now.AddDays(-1.) }
    let future = { trade with Timestamp=now.AddDays(1.) }
    let good,errors = validateTradesAt now (TradeValidationConfig.createDefault()) [stale;trade;future]
    Assert.Single(good) |> ignore
    match errors with
    | [ ValidationError.StaleTimestamp _; ValidationError.FutureTimestamp _ ] -> ()
    | _ -> failwithf "%A" errors
    let stream = [stale;trade;future] |> Seq.map MarketEvent.Trade
    let replay () = Meridian.FSharp.Pipeline.Transforms.validateAndFilterAt now stream |> Seq.exactlyOne
    Assert.Equal(MarketEvent.Trade trade,replay())
    Assert.Equal(replay(),replay())

open Meridian.FSharp.Validation.ValidationPipeline
open Meridian.FSharp.Pipeline.Transforms

[<Fact>]
let ``Replay checks both clocks, preserves error order and never measures wall time`` () =
    let cutoff = DateTimeOffset.UnixEpoch
    let future = cutoff.AddTicks 1L
    let stale = cutoff.AddMinutes(-5.).AddTicks(-1L)
    let quote = { createValidQuote() with Timestamp = stale; ExchangeTimestamp = Some future }
    let config = QuoteValidationConfig.createDefault()
    let result = MarketEventValidation.validateQuoteEventAt cutoff config quote
    Assert.Equal(result, MarketEventValidation.validateQuoteEventAt cutoff config quote)
    Assert.Equal(TimeSpan.Zero, result.ValidationDuration)
    Assert.True(result.Event.IsNone)
    match result.Errors with
    | [ ValidationError.StaleTimestamp(age, limit); ValidationError.FutureTimestamp(observed, decision) ] ->
        Assert.Equal(cutoff - stale, age)
        Assert.Equal(config.MaxTimestampAge, limit)
        Assert.Equal(future, observed)
        Assert.Equal(cutoff, decision)
    | other -> failwithf "Unexpected replay errors %A" other
    let trade = { createValidTrade() with Timestamp = future; ExchangeTimestamp = Some future }
    let rejected = MarketEventValidation.validateTradeEventAt cutoff (TradeValidationConfig.createHistorical()) trade
    Assert.Single(rejected.Errors) |> ignore
    Assert.True(rejected.Event.IsNone)

[<Fact>]
let ``Archived filters use a hard cutoff on every event while live ticks retain one second of skew`` () =
    let now = DateTimeOffset.UnixEpoch
    let quote = { createValidQuote() with Timestamp = now.AddTicks 1L }
    let trade = { createValidTrade() with Timestamp = now; ExchangeTimestamp = Some (now.AddTicks 1L) }
    let heartbeat = MarketEvent.Heartbeat(now, "ok")
    let events = [ MarketEvent.Quote quote; heartbeat; MarketEvent.Trade trade; MarketEvent.Heartbeat(now.AddTicks 1L, "future") ]
    let accepted, rejected = MarketEventValidation.partitionByValidityAt now events
    Assert.Equal<MarketEvent list>([heartbeat], accepted)
    Assert.Equal<MarketEvent list>(accepted, validateAndFilterAt now events |> Seq.toList)
    Assert.Equal<MarketEvent list>([events.[0]; events.[2]; events.[3]], rejected |> List.map fst)
    Assert.True(validateQuoteAt now (QuoteValidationConfig.createStrict()) quote |> Result.isOk)

[<Fact>]
let ``Replay is inclusive at age and cutoff boundaries across UTC offsets`` () =
    let now = DateTimeOffset.UnixEpoch
    let maxAge = TimeSpan.FromSeconds 5.
    let config = TradeValidationConfig.createRealTimeUnsequenced()
    let property (arrival: int) (exchange: int) =
        let offset x = now.AddTicks((int64 x * 1000003L) % 60000000L).ToOffset(TimeSpan.FromHours 5.5)
        let within ts = ts <= now && now - ts <= maxAge
        let trade = { createValidTrade() with Timestamp = offset arrival; ExchangeTimestamp = Some(offset exchange) }
        let result = validateTradeWithClock (ValidationClock.Replay now) config trade
        Result.isOk result = (within trade.Timestamp && within trade.ExchangeTimestamp.Value)
    FsCheck.Check.One(FsCheck.Config.QuickThrowOnFailure.WithMaxTest(250).WithReplay(Some { Rnd = FsCheck.Rnd(20270105UL); Size = None }), property)
    for ts in [now; now - maxAge] do
        let trade = { createValidTrade() with Timestamp = ts; ExchangeTimestamp = Some now }
        Assert.True((MarketEventValidation.validateTradeEventAt now config trade).Event.IsSome)
    Assert.Throws<ArgumentException>(fun () ->
        Validate.observationTime (ValidationClock.Replay now) (TimeSpan.FromTicks -1L) now None |> ignore) |> ignore

[<Fact>]
let ``Bar values only become visible on completion and malformed intervals cannot overflow`` () =
    let start = DateTimeOffset.UnixEpoch
    let at ts seconds cutoff =
        let bar = MarketEvent.Bar { Symbol = "ABC"; Open = 9m; Low = 8m; High = 12m; Close = 10m
                                    Volume = 200L; Timestamp = ts; PeriodSeconds = seconds }
        MarketEventValidation.validateWithClock (ValidationClock.Replay cutoff) bar |> Result.isOk
    let finish = start.AddMinutes 1.
    Assert.False(at start 60 (finish.AddTicks -1L))
    Assert.True(at start 60 finish)
    Assert.True(at start 60 (finish.ToOffset(TimeSpan.FromHours -5.)))
    Assert.False(at start 0 finish)
    Assert.False(at start -1 finish)
    Assert.False(at DateTimeOffset.MaxValue Int32.MaxValue DateTimeOffset.MaxValue)

[<Fact>]
let ``Interop checks independent provider and exchange clocks without overwriting evidence`` () =
    let now = DateTimeOffset.UnixEpoch
    let future = now.AddTicks 1L
    let clock = ValidationClock.Replay now
    let trade = { createValidTrade() with Timestamp = now; ExchangeTimestamp = Some future }
    let quote = { createValidQuote() with Timestamp = now; ExchangeTimestamp = Some future }
    let checkTrade item observed =
        Meridian.FSharp.Interop.TradeValidator.ValidateWithClock(clock, item, TradeValidationConfig.createDefault(), observed)
    let checkQuote item observed =
        Meridian.FSharp.Interop.QuoteValidator.ValidateWithClock(clock, item, QuoteValidationConfig.createDefault(), observed)
    Assert.False((checkTrade trade now).IsSuccess)
    Assert.False((checkQuote quote now).IsSuccess)
    let earlier = now.AddTicks -1L
    let visibleTrade = { trade with ExchangeTimestamp = Some earlier }
    let visibleQuote = { quote with ExchangeTimestamp = Some earlier }
    Assert.False((checkTrade visibleTrade future).IsSuccess)
    Assert.False((checkQuote visibleQuote future).IsSuccess)
    Assert.Equal(visibleTrade, (checkTrade visibleTrade now).Value)
    Assert.Equal(visibleQuote, (checkQuote visibleQuote now).Value)

[<Fact>]
let ``Typed replay batches preserve input order and report each late observation without live skew`` () =
    let now = DateTimeOffset.UnixEpoch
    let cutoff = ValidationClock.Replay now
    let late = now.AddTicks 1L
    let trade = { createValidTrade() with Timestamp = now; ExchangeTimestamp = None }
    let quote = { createValidQuote() with Timestamp = now; ExchangeTimestamp = None }
    let previous = { trade with Timestamp = now.AddSeconds -1. }
    let next = { quote with Timestamp = late }
    let trades = [ trade; {trade with ExchangeTimestamp = Some late}; previous; {trade with Timestamp = late} ]
    let quotes = [ next; quote; {quote with ExchangeTimestamp = Some late} ]
    let t = TradeValidationConfig.createRealTimeUnsequenced()
    let q = QuoteValidationConfig.createStrict()
    let acceptedTrades, tradeErrors = validateTradesWithClock cutoff t trades
    let acceptedQuotes, quoteErrors = validateQuotesWithClock cutoff q quotes
    Assert.Equal<TradeEvent list>([trade;previous], acceptedTrades)
    Assert.Equal<QuoteEvent list>([quote], acceptedQuotes)
    let errors = List.replicate 2 (ValidationError.FutureTimestamp(late,now))
    Assert.Equal<ValidationError list>(errors, tradeErrors)
    Assert.Equal<ValidationError list>(errors, quoteErrors)
    Assert.Equal<TradeEvent list>(trades, validateTradesAt now t trades |> fst)
    Assert.Equal<QuoteEvent list>(quotes, validateQuotesAt now q quotes |> fst)
