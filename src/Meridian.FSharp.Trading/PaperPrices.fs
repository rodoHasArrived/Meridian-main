namespace Meridian.FSharp.Trading

open System
open System.Runtime.CompilerServices
open Meridian.Execution.Sdk

module private Observations =
    let inline first (preferred: Nullable<decimal>) fallback =
        if preferred.HasValue then preferred else fallback

    let inline includePrice better (current: Nullable<decimal>) (candidate: Nullable<decimal>) =
        if candidate.HasValue && (not current.HasValue || better candidate.Value current.Value) then candidate
        else current

/// Normalized paper prices. Feed capture, evidence and freshness filtering stay in
/// C#. A bar extreme can widen the envelope but cannot substitute for a trade.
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

    member private this.Quote side = if side = OrderSide.Buy then this.Ask else this.Bid
    member private this.TradeOrClose = Observations.first this.LastTrade this.BarClose
    member this.Touch side = Observations.first (this.Quote side) this.TradeOrClose
    member this.Trigger side = Observations.first this.TradeOrClose (this.Quote side)

    member this.MidPrice =
        if this.Bid.HasValue && this.Ask.HasValue then Nullable ((this.Bid.Value + this.Ask.Value) / 2m)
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
