namespace Meridian.FSharp.Trading

open System

[<RequireQualifiedAccess>]
type FillOrderKind = Market | Limit | StopMarket | StopLimit | Unsupported

[<RequireQualifiedAccess>]
type FillAction = Resting | Market | Limit

[<Struct>]
type TriggerDecision =
    { IsTriggered: bool
      NewlyTriggered: bool
      Action: FillAction }

/// Pure execution rules shared by bar and order-book simulations.
module FillRules =
    /// The observation is the bar high/low or best ask/bid for a buy/sell.
    let ResolveTrigger (kind, isBuy, alreadyTriggered, stop: Nullable<decimal>, observation: Nullable<decimal>) =
        let triggered =
            alreadyTriggered ||
            (if stop.HasValue then
                 observation.HasValue &&
                 (if isBuy then observation.Value >= stop.Value else observation.Value <= stop.Value)
             else
                 // Plain orders also report a trigger on their first evaluation.
                 kind = FillOrderKind.Market || kind = FillOrderKind.Limit)

        let action =
            match kind with
            | FillOrderKind.Market -> FillAction.Market
            | FillOrderKind.Limit -> FillAction.Limit
            | FillOrderKind.StopMarket -> if triggered then FillAction.Market else FillAction.Resting
            | FillOrderKind.StopLimit -> if triggered then FillAction.Limit else FillAction.Resting
            | FillOrderKind.Unsupported -> FillAction.Resting

        { IsTriggered = triggered
          NewlyTriggered = triggered && not alreadyTriggered
          Action = action }

    /// Return the price before model-specific slippage, impact and tick rounding.
    /// An empty price leaves the order working without discarding its trigger.
    let inline private barPrice (kind, decision: TriggerDecision, isBuy, conservative,
                  stop: Nullable<decimal>, limit: Nullable<decimal>,
                  openPrice: decimal, high: decimal, low: decimal, close: decimal) =
        let triggerPrice () = if isBuy then max stop.Value openPrice else min stop.Value openPrice
        match decision.Action with
        | FillAction.Resting -> Nullable()
        | FillAction.Market ->
            if conservative && decision.NewlyTriggered && kind = FillOrderKind.StopMarket then
                Nullable(triggerPrice ())
            else
                Nullable((openPrice + close) / 2m)
        | FillAction.Limit ->
            let price = limit.Value
            let marketable at = if isBuy then at <= price else at >= price
            let extreme = if isBuy then low else high
            if not conservative then
                if marketable extreme then Nullable price else Nullable()
            elif decision.NewlyTriggered && kind = FillOrderKind.StopLimit then
                // A gap beyond the limit leaves a resting limit for subsequent bars.
                if not (marketable (triggerPrice ())) then Nullable()
                elif isBuy then Nullable(min price high)
                else Nullable(max price low)
            // A marketable open gets price improvement. A later touch needs trade-through.
            elif marketable openPrice then Nullable openPrice
            elif extreme <> price && marketable extreme then Nullable price
            else Nullable()

    let EvaluateBar (kind, isBuy, alreadyTriggered, conservative, stop, limit, openPrice, high, low, close) =
        let observation = if isBuy then high else low
        let trigger = ResolveTrigger(kind, isBuy, alreadyTriggered, stop, Nullable observation)
        let price = barPrice(kind, trigger, isBuy, conservative, stop, limit, openPrice, high, low, close)
        struct (trigger, price)
