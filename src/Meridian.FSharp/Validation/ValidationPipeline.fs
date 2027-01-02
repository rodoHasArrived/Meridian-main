/// Validation pipeline for composing multiple validators.
/// Provides a fluent API for building validation workflows.
module Meridian.FSharp.Validation.ValidationPipeline

open System
open Meridian.FSharp.Domain.MarketEvents
open Meridian.FSharp.Domain.Integrity
open Meridian.FSharp.Validation.ValidationTypes
open Meridian.FSharp.Validation.TradeValidator
open Meridian.FSharp.Validation.QuoteValidator

/// Result of validating a market event.
type ValidatedEvent<'T> = {
    /// The validated event (if successful)
    Event: 'T option
    /// List of validation errors (if any)
    Errors: ValidationError list
    /// Original timestamp
    Timestamp: DateTimeOffset
    /// Validation duration
    ValidationDuration: TimeSpan
}

/// Pipeline stage for validation
type ValidationStage<'TIn, 'TOut> = 'TIn -> ValidationResult<'TOut>

/// Validation pipeline builder
type ValidationPipeline<'T> = {
    Stages: ('T -> ValidationResult<'T>) list
}

/// Pipeline operations
module ValidationPipeline =

    /// Create an empty pipeline
    [<CompiledName("Create")>]
    let create<'T> () : ValidationPipeline<'T> = { Stages = [] }

    /// Add a validation stage to the pipeline
    [<CompiledName("AddStage")>]
    let addStage (stage: 'T -> ValidationResult<'T>) (pipeline: ValidationPipeline<'T>) : ValidationPipeline<'T> =
        { Stages = pipeline.Stages @ [stage] }

    /// Add a predicate-based validation stage
    [<CompiledName("AddPredicate")>]
    let addPredicate (predicate: 'T -> bool) (errorFactory: 'T -> ValidationError) (pipeline: ValidationPipeline<'T>) : ValidationPipeline<'T> =
        let stage value =
            if predicate value then Ok value
            else Error [errorFactory value]
        addStage stage pipeline

    /// Run the pipeline on a value
    [<CompiledName("Run")>]
    let run (pipeline: ValidationPipeline<'T>) (value: 'T) : ValidationResult<'T> =
        pipeline.Stages
        |> List.fold (fun acc stage ->
            match acc with
            | Ok v -> stage v
            | Error e -> Error e) (Ok value)

    /// Run the pipeline and collect all errors (doesn't short-circuit)
    [<CompiledName("RunCollectErrors")>]
    let runCollectErrors (pipeline: ValidationPipeline<'T>) (value: 'T) : ValidationResult<'T> =
        let results = pipeline.Stages |> List.map (fun stage -> stage value)
        let errors = results |> List.collect (function Error e -> e | Ok _ -> [])
        if List.isEmpty errors then Ok value
        else Error errors

/// Market event validation pipeline
module MarketEventValidation =

    // Only live adapters measure latency. A replay record contains no ambient timing.
    let private wrap timestamp duration result =
        { Event = Result.toOption result
          Errors = match result with Ok _ -> [] | Error errors -> errors
          Timestamp = timestamp
          ValidationDuration = duration }

    [<CompiledName("ValidateTradeEventAt")>]
    let validateTradeEventAt cutoff config (trade: TradeEvent) =
        validateTradeWithClock (ValidationClock.Replay cutoff) config trade
        |> wrap trade.Timestamp TimeSpan.Zero

    [<CompiledName("ValidateQuoteEventAt")>]
    let validateQuoteEventAt cutoff config (quote: QuoteEvent) =
        validateQuoteWithClock (ValidationClock.Replay cutoff) config quote
        |> wrap quote.Timestamp TimeSpan.Zero

    [<CompiledName("ValidateTradeEvent")>]
    let validateTradeEvent config (trade: TradeEvent) =
        let start = Diagnostics.Stopwatch.GetTimestamp()
        let result = validateTrade config trade
        wrap trade.Timestamp (Diagnostics.Stopwatch.GetElapsedTime start) result

    [<CompiledName("ValidateQuoteEvent")>]
    let validateQuoteEvent config (quote: QuoteEvent) =
        let start = Diagnostics.Stopwatch.GetTimestamp()
        let result = validateQuote config quote
        wrap quote.Timestamp (Diagnostics.Stopwatch.GetElapsedTime start) result

    let validateWithClock clock (event: MarketEvent) : ValidationResult<MarketEvent> =
        match event with
        | MarketEvent.Trade trade ->
            validateTradeWithClock clock (TradeValidationConfig.createDefault()) trade
            |> ValidationResult.map MarketEvent.Trade
        | MarketEvent.Quote quote ->
            validateQuoteWithClock clock (QuoteValidationConfig.createDefault()) quote
            |> ValidationResult.map MarketEvent.Quote
        | other ->
            // Other feeds have no tick age limit, but must still respect the replay cutoff.
            match clock with
            | ValidationClock.Live _ -> Ok other
            | ValidationClock.Replay cutoff ->
                match other with
                | MarketEvent.Bar bar when bar.PeriodSeconds <= 0 ->
                    Error [ValidationError.Custom("PeriodSeconds", "Bar duration must be positive.")]
                // A bar's timestamp is its start. Compare elapsed time so an
                // interval beyond DateTimeOffset.MaxValue fails without overflow.
                | MarketEvent.Bar bar when cutoff - bar.Timestamp < TimeSpan.FromSeconds(float bar.PeriodSeconds) ->
                    Error [ValidationError.Custom("Timestamp", "Bar is incomplete at the replay cutoff.")]
                | _ ->
                    Validate.observationTime clock TimeSpan.MaxValue (MarketEvent.getTimestamp other) None
                    |> Result.map (fun _ -> other)

    [<CompiledName("ValidateMarketEventAt")>]
    let validateMarketEventAt now event = validateWithClock (ValidationClock.Live now) event

    [<CompiledName("ValidateMarketEvent")>]
    let validateMarketEvent event = validateMarketEventAt DateTimeOffset.UtcNow event

    /// Filter a sequence of events, keeping only valid ones
    [<CompiledName("FilterValid")>]
    let filterValid (events: MarketEvent seq) : MarketEvent seq =
        events
        |> Seq.choose (fun event ->
            match validateMarketEvent event with
            | Ok e -> Some e
            | Error _ -> None)

    let private partition validate (events: MarketEvent list) : MarketEvent list * (MarketEvent * ValidationError list) list =
        let valid, invalid =
            events
            |> List.fold (fun (valid, invalid) event ->
                match validate event with
                | Ok e -> (e :: valid, invalid)
                | Error errors -> (valid, (event, errors) :: invalid)
            ) ([], [])
        (List.rev valid, List.rev invalid)

    [<CompiledName("PartitionByValidityAt")>]
    let partitionByValidityAt cutoff events = partition (validateWithClock (ValidationClock.Replay cutoff)) events

    [<CompiledName("PartitionByValidity")>]
    let partitionByValidity events = partition (validateMarketEventAt DateTimeOffset.UtcNow) events

    /// Convert validation errors to integrity events
    [<CompiledName("ErrorsToIntegrityEvents")>]
    let errorsToIntegrityEvents (symbol: string) (timestamp: DateTimeOffset) (seqNum: int64) (errors: ValidationError list) : IntegrityEvent list =
        errors
        |> List.map (fun error ->
            { Symbol = symbol
              Timestamp = timestamp
              Severity = IntegritySeverity.Warning
              EventType = IntegrityEventType.DataQualityIssue(error.Description)
              SequenceNumber = seqNum
              StreamId = None
              Venue = None })

/// Fluent API for building validation pipelines
type TradeValidationPipelineBuilder() =
    let mutable stages: (TradeEvent -> ValidationResult<TradeEvent>) list = []

    /// Add price validation
    member this.WithPriceValidation(maxPrice: decimal) =
        stages <- stages @ [fun t ->
            Validate.price maxPrice t.Price
            |> ValidationResult.map (fun _ -> t)]
        this

    /// Add quantity validation
    member this.WithQuantityValidation(maxQty: int64) =
        stages <- stages @ [fun t ->
            Validate.quantity maxQty t.Quantity
            |> ValidationResult.map (fun _ -> t)]
        this

    /// Add symbol validation
    member this.WithSymbolValidation(maxLen: int) =
        stages <- stages @ [fun t ->
            Validate.symbol maxLen t.Symbol
            |> ValidationResult.map (fun _ -> t)]
        this

    /// Add custom validation
    member this.WithCustomValidation(validator: TradeEvent -> ValidationResult<TradeEvent>) =
        stages <- stages @ [validator]
        this

    /// Build and run the pipeline
    member this.Validate(trade: TradeEvent) : ValidationResult<TradeEvent> =
        stages
        |> List.fold (fun acc stage ->
            match acc with
            | Ok t -> stage t
            | Error e -> Error e) (Ok trade)

/// Create a new trade validation pipeline builder
[<CompiledName("CreateTradeValidator")>]
let createTradeValidator () = TradeValidationPipelineBuilder()
