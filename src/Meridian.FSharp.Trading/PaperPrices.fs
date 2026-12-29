namespace Meridian.FSharp.Trading

open System
open System.Runtime.CompilerServices

module private Observations =
    let inline includePrice better (current: Nullable<decimal>) (candidate: Nullable<decimal>) =
        if candidate.HasValue && (not current.HasValue || better candidate.Value current.Value) then candidate
        else current

/// Normalized paper prices. C# captures the feed and retains the admitted evidence. A bar extreme can widen the envelope but cannot substitute for a trade.
[<Struct; IsReadOnly>]
type PaperPrices =
    { Bid: Nullable<decimal>
      Ask: Nullable<decimal>
      LastTrade: Nullable<decimal>
      BarLow: Nullable<decimal>
      BarHigh: Nullable<decimal>
      BarClose: Nullable<decimal> }

    member this.HasAnyObservation =
        this.Bid.HasValue || this.Ask.HasValue || this.LastTrade.HasValue ||
        this.BarLow.HasValue || this.BarHigh.HasValue || this.BarClose.HasValue

    member this.SelectTouch side = PriceSelection.Touch(side, this.Bid, this.Ask, this.LastTrade, this.BarClose)
    member this.SelectTrigger side = PriceSelection.Trigger(side, this.Bid, this.Ask, this.LastTrade, this.BarClose)
    member this.Touch side = PriceSelection.touchPrice side this.Bid this.Ask this.LastTrade this.BarClose
    member this.Trigger side = PriceSelection.triggerPrice side this.Bid this.Ask this.LastTrade this.BarClose

    member this.MidPrice =
        if this.Bid.HasValue && this.Ask.HasValue then Nullable (PriceArithmetic.midpoint this.Bid.Value this.Ask.Value)
        else Nullable()

    member this.EnvelopeLow =
        let low = Observations.includePrice (<) this.Bid this.LastTrade
        let low = Observations.includePrice (<) low this.BarLow
        let low = Observations.includePrice (<) low this.BarClose
        Observations.includePrice (<) low this.Ask

    member this.EnvelopeHigh =
        let high = Observations.includePrice (>) this.Ask this.LastTrade
        let high = Observations.includePrice (>) high this.BarHigh
        let high = Observations.includePrice (>) high this.BarClose
        Observations.includePrice (>) high this.Bid

    member this.Clamp price =
        let low = this.EnvelopeLow
        let high = this.EnvelopeHigh
        let bounded = if low.HasValue && price < low.Value then low.Value else price
        if high.HasValue && bounded > high.Value then high.Value else bounded
