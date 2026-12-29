namespace Meridian.FSharp.Trading

open System
open Meridian.Execution.Sdk

/// Future skew and old observations have different operational causes.
type TickStatus =
    | Missing = 0
    | Unfiltered = 1
    | Current = 2
    | Expired = 3
    | Future = 4

[<Struct>]
type TickWindow =
    { Quote: TickStatus
      Trade: TickStatus }
    member private this.Usable status = status = TickStatus.Current || status = TickStatus.Unfiltered
    member this.UseQuote = this.Usable this.Quote
    member this.UseTrade = this.Usable this.Trade
    member this.Stalled =
        (this.Quote <> TickStatus.Missing || this.Trade <> TickStatus.Missing) &&
        not (this.UseQuote || this.UseTrade)

module PriceFreshness =
    // Compare elapsed instants. Forming asOf +/- window can overflow near the
    // date boundaries. Both endpoints of the symmetric window are inclusive.
    let private status (observed: DateTimeOffset) (asOf: DateTimeOffset) (window: TimeSpan) =
        let ageTicks = asOf.UtcTicks - observed.UtcTicks
        if ageTicks > window.Ticks then TickStatus.Expired
        elif -ageTicks > window.Ticks then TickStatus.Future
        else TickStatus.Current

    let IsCurrent (observed, asOf, window) = status observed asOf window = TickStatus.Current

    let private classify asOf (window: Nullable<TimeSpan>) (at: Nullable<DateTimeOffset>) =
        if not at.HasValue then TickStatus.Missing
        elif not window.HasValue then TickStatus.Unfiltered
        else status at.Value asOf window.Value

    let Assess (quote, trade, asOf, window) =
        { Quote = classify asOf window quote; Trade = classify asOf window trade }

type PriceOrigin =
    | None = 0
    | Bid = 1
    | Ask = 2
    | LastTrade = 3
    | BarClose = 4
    | Midpoint = 5

type SelectionReason =
    | NoObservation = 0
    | Preferred = 1
    | MissingTouch = 2
    | MissingTrade = 3
    | MissingTouchAndTrade = 4
    | MissingTradeAndClose = 5
    | StalledFeed = 6
    | InvalidSide = 7
    | MidpointFloor = 8
    | OneSidedMark = 9
    | MissingMidpoint = 10

type QuoteShape =
    | Missing = 0
    | BidOnly = 1
    | AskOnly = 2
    | TwoSided = 3
    | Locked = 4
    | Crossed = 5

/// Origin is the selected field in the supplied observation. The caller
/// retains the feed, timestamp and any synthetic provenance separately.
[<Struct>]
type SelectedPrice =
    { Price: Nullable<decimal>
      Origin: PriceOrigin
      Reason: SelectionReason }

module PriceSelection =
    let private selected origin reason value =
        { Price = Nullable value; Origin = origin; Reason = reason }

    let private missing reason =
        { Price = Nullable(); Origin = PriceOrigin.None; Reason = reason }

    let Stalled = missing SelectionReason.StalledFeed

    let private positive (price: Nullable<decimal>) = price.GetValueOrDefault() > 0m

    /// A crossed book is diagnostic. The matching policy still uses the
    /// observed side and the envelope, never a synthesized crossing price.
    let Shape (bid: Nullable<decimal>, ask: Nullable<decimal>) =
        if not (positive bid) then (if positive ask then QuoteShape.AskOnly else QuoteShape.Missing)
        elif not (positive ask) then QuoteShape.BidOnly
        elif bid.Value > ask.Value then QuoteShape.Crossed
        elif bid.Value = ask.Value then QuoteShape.Locked
        else QuoteShape.TwoSided

    let ValidSide side = side = OrderSide.Buy || side = OrderSide.Sell

    // Specialize one precedence rule for callers that only need a price
    // and callers that also retain the source and reason.
    let inline private choose trigger side bid ask trade close emit =
        if not (ValidSide side) then emit PriceOrigin.None SelectionReason.InvalidSide (Nullable())
        elif trigger && positive trade then emit PriceOrigin.LastTrade SelectionReason.Preferred trade
        elif trigger && positive close then emit PriceOrigin.BarClose SelectionReason.MissingTrade close
        else
            let reason = if trigger then SelectionReason.MissingTradeAndClose else SelectionReason.Preferred
            if side = OrderSide.Buy && positive ask then emit PriceOrigin.Ask reason ask
            elif side = OrderSide.Sell && positive bid then emit PriceOrigin.Bid reason bid
            elif not trigger && positive trade then emit PriceOrigin.LastTrade SelectionReason.MissingTouch trade
            elif not trigger && positive close then emit PriceOrigin.BarClose SelectionReason.MissingTouchAndTrade close
            else emit PriceOrigin.None SelectionReason.NoObservation (Nullable())

    let inline private explain origin reason price = { Price = price; Origin = origin; Reason = reason }
    let inline private priceOnly _ _ price = price

    let Touch (side, bid, ask, trade, close) = choose false side bid ask trade close explain
    let Trigger (side, bid, ask, trade, close) = choose true side bid ask trade close explain

    let internal touchPrice side bid ask trade close = choose false side bid ask trade close priceOnly
    let internal triggerPrice side bid ask trade close = choose true side bid ask trade close priceOnly

    /// A risk mark can use the opposite side of a one-sided book. An execution
    /// touch cannot. Keep the provider's midpoint rather than recomputing it.
    let RiskQuote (side: Nullable<OrderSide>, bid: decimal, ask: decimal, midpoint: Nullable<decimal>) =
        let touch =
            if side.HasValue then Touch(side.Value, Nullable bid, Nullable ask, Nullable(), Nullable())
            else missing SelectionReason.NoObservation
        if touch.Reason = SelectionReason.InvalidSide then touch
        elif positive midpoint && midpoint.Value > touch.Price.GetValueOrDefault() then
            let reason = if touch.Price.HasValue then SelectionReason.MidpointFloor else SelectionReason.Preferred
            selected PriceOrigin.Midpoint reason midpoint.Value
        elif touch.Price.HasValue then touch
        elif ask > 0m && bid > 0m then selected PriceOrigin.Ask SelectionReason.MissingMidpoint ask
        elif ask > 0m then selected PriceOrigin.Ask SelectionReason.OneSidedMark ask
        elif bid > 0m then selected PriceOrigin.Bid SelectionReason.OneSidedMark bid
        else missing SelectionReason.NoObservation
