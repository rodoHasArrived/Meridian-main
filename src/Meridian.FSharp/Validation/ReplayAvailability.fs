/// Check information availability before projecting a retained provider payload
/// into a tick. The projection drops several clocks, including correction time.
module Meridian.FSharp.Validation.ReplayAvailability

open System
open Meridian.Contracts.Domain.Enums
open Meridian.Contracts.Domain.Events
open Meridian.Contracts.Domain.Models
open Meridian.FSharp.Validation.ValidationTypes

let private invalid field reason = Error [ValidationError.Custom(field, reason)]

/// A provider timestamp can be more precise than the 100 ns cutoff tick.
let private observed cutoff timestamp remainder =
    if remainder > 99uy then invalid "NanosecondRemainder" "Expected a value from 0 to 99."
    elif timestamp > cutoff then Error [ValidationError.FutureTimestamp(timestamp, cutoff)]
    elif timestamp = cutoff && remainder > 0uy then invalid "Timestamp" "Observation is after the cutoff tick."
    else Ok ()

let private later cutoff (timestamp: Nullable<DateTimeOffset>) =
    timestamp.HasValue && timestamp.Value > cutoff

// Use decimal for the cutoff conversion. Multiplying DateTimeOffset ticks by
// 100 in int64 would overflow outside the native Unix nanosecond range.
let private nanosAfter (cutoff: DateTimeOffset) (value: Nullable<int64>) =
    value.HasValue && decimal value.Value > decimal (cutoff.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100m

let private printTime cutoff timestamp remainder (origin: TradeOrigin) =
    if not (isNull origin) &&
       (later cutoff origin.AmendmentKnownAt || later cutoff origin.ProviderReceivedTime ||
        later cutoff origin.ParticipantTime || later cutoff origin.ReportingFacilityTime ||
        nanosAfter cutoff origin.SipNanoseconds || nanosAfter cutoff origin.ParticipantNanoseconds ||
        nanosAfter cutoff origin.ReportingFacilityNanoseconds) then
        invalid "TradeOrigin" "Trade or amendment was unavailable at the replay cutoff."
    else
        // A retained report can have more precision in either the provider
        // metadata or the top-level row. Neither can mask a later clock.
        let precision =
            if isNull origin || not origin.NanosecondRemainder.HasValue then remainder
            else max remainder origin.NanosecondRemainder.Value
        observed cutoff timestamp precision

let private historicalBar cutoff (bar: HistoricalBar) =
    match bar.AggregateWindow with
    | null ->
        // A date-only row has no intraday close time. Its midnight storage
        // identity cannot establish that the daily high or close was known.
        if cutoff - bar.ToTimestampUtc() >= TimeSpan.FromDays 1. then Ok ()
        else invalid "SessionDate" "No completed daily interval at the replay cutoff."
    | window when window.IsPartial || window.Duration <= TimeSpan.Zero || cutoff - window.StartUtc < window.Duration ->
        invalid "AggregateWindow" "Expected a complete historical bar at the replay cutoff."
    | _ -> Ok ()

let private lateComponent cutoff (data: OptionObservationComponent) =
    not (isNull data) &&
    (later cutoff data.SourceTimestamp || later cutoff data.ReceiptTimestamp || nanosAfter cutoff data.TimestampNanoseconds)

let private lateOption cutoff (quote: OptionQuote) =
    isNull quote || quote.Timestamp > cutoff ||
    (match quote.Observation with
     | null -> false
     | data ->
         data.ReceiptTimestamp > cutoff || later cutoff data.ContractReceiptTimestamp ||
         lateComponent cutoff data.Quote || lateComponent cutoff data.Trade ||
         lateComponent cutoff data.Underlying || lateComponent cutoff data.Day ||
         (data.OpenInterestSourceDate.HasValue && data.OpenInterestSourceDate.Value > DateOnly.FromDateTime cutoff.UtcDateTime))

let private payloadTime cutoff (kind: MarketEventType) (payload: MarketEventPayload) =
    let at timestamp = observed cutoff timestamp 0uy
    match kind, payload with
    | MarketEventType.Trade, (:? Trade as trade) ->
        let remainder =
            match trade.Origin with
            | null -> 0uy
            | origin when origin.SipNanoseconds.HasValue -> byte (origin.SipNanoseconds.Value % 100L)
            | _ -> 0uy
        printTime cutoff trade.Timestamp remainder trade.Origin
    | (MarketEventType.BboQuote | MarketEventType.Quote), (:? BboQuotePayload as quote) ->
        match quote.Origin with
        | null -> at quote.Timestamp
        | origin when later cutoff origin.ParticipantTime || later cutoff origin.ProviderReceivedTime ->
            invalid "QuoteOrigin" "Quote was unavailable at the replay cutoff."
        | origin -> observed cutoff quote.Timestamp origin.NanosecondRemainder
    | MarketEventType.AggregateBar, (:? AggregateBarPayload as bar) ->
        if bar.IsPartial || bar.EndTime <= bar.StartTime || bar.EndTime > cutoff then
            invalid "EndTime" "Expected a complete aggregate bar at the replay cutoff."
        else Ok ()
    | MarketEventType.HistoricalBar, (:? HistoricalBar as bar) -> historicalBar cutoff bar
    | MarketEventType.HistoricalTrade, (:? HistoricalTrade as trade) ->
        printTime cutoff trade.Timestamp (max trade.NanosecondRemainder trade.SourceNanosecondRemainder) trade.Origin
    | MarketEventType.HistoricalQuote, (:? HistoricalQuote as quote) -> observed cutoff quote.Timestamp quote.NanosecondRemainder
    | MarketEventType.HistoricalAuction, (:? HistoricalAuction as auction) ->
        let late (price: AuctionPrice) = isNull price || price.Timestamp > cutoff
        if Seq.exists late auction.OpeningAuctions || Seq.exists late auction.ClosingAuctions then
            invalid "AuctionPrice" "Auction contains an unavailable observation."
        else Ok ()
    | MarketEventType.TradeAmendment, (:? TradeAmendment as amendment) -> at amendment.Timestamp
    | MarketEventType.EquityPriceReport, (:? EquityPriceReport as report) ->
        printTime cutoff report.Timestamp report.NanosecondRemainder report.Origin
    | (MarketEventType.L2Snapshot | MarketEventType.Depth), (:? LOBSnapshot as book) -> at book.Timestamp
    | (MarketEventType.L2Snapshot | MarketEventType.Depth), (:? L2SnapshotPayload as book) when not (isNull book.Snapshot) ->
        at book.Snapshot.Timestamp
    | MarketEventType.OrderFlow, (:? OrderFlowStatistics as flow) -> at flow.Timestamp
    | MarketEventType.Integrity, (:? IntegrityEvent as event) -> at event.Timestamp
    | MarketEventType.Integrity, (:? DepthIntegrityEvent as event) -> at event.Timestamp
    | MarketEventType.OptionQuote, (:? OptionQuote as quote) ->
        if lateOption cutoff quote then invalid "OptionQuote" "Option contains an unavailable observation."
        else Ok ()
    | MarketEventType.OptionTrade, (:? OptionTrade as trade) -> at trade.Timestamp
    | MarketEventType.OptionGreeks, (:? GreeksSnapshot as snapshot) -> at snapshot.Timestamp
    | MarketEventType.OptionChain, (:? OptionChainSnapshot as chain) ->
        let receipt = chain.Observation
        if chain.Timestamp > cutoff ||
           (not (isNull receipt) && (receipt.ReceiptTimestamp > cutoff || lateComponent cutoff receipt.Underlying)) ||
           Seq.exists (lateOption cutoff) chain.Calls || Seq.exists (lateOption cutoff) chain.Puts then
            invalid "OptionChain" "Chain contains an unavailable observation."
        else Ok ()
    | MarketEventType.OpenInterest, (:? OpenInterestUpdate as update) -> at update.Timestamp
    | MarketEventType.OrderAdd, (:? OrderAdd as order) -> at order.PriorityTimestamp
    | MarketEventType.OrderModify, (:? OrderModify)
    | MarketEventType.OrderCancel, (:? OrderCancel)
    | MarketEventType.OrderExecute, (:? OrderExecute)
    | MarketEventType.OrderReplace, (:? OrderReplace)
    | (MarketEventType.Heartbeat | MarketEventType.ConnectionStatus), (:? MarketEventPayload.HeartbeatPayload) -> Ok ()
    | _ -> invalid "Payload" $"Missing, mismatched or unsupported replay payload for {kind}."

/// The receipt stamp is absent on older archives. The envelope and all
/// available stamps are independent evidence, none can move the cutoff.
let validate cutoff kind payload envelope (receivedAt: DateTimeOffset) exchange maxAge =
    let timestamps = Validate.observationTime (ValidationClock.Replay cutoff) maxAge envelope (Option.ofNullable exchange)
    let receipt =
        if receivedAt = DateTimeOffset.MinValue || receivedAt = envelope then Ok ()
        else observed cutoff receivedAt 0uy
    ValidationResult.combine timestamps receipt
    |> Result.bind (fun _ -> payloadTime cutoff kind payload)
