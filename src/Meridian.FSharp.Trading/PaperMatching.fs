namespace Meridian.FSharp.Trading

open System
open Meridian.Execution.Sdk

[<Struct; RequireQualifiedAccess>]
type PaperExecution =
    | NoMarketData
    | Resting
    | Fill of Price: decimal

/// Paper stops use a trade-preferred trigger and a side-specific executable price.
/// Unlike a bar simulation, an ordinary paper order never sets the stop flag.
module PaperMatching =
    let inline private wait (prices: PaperPrices) =
        if prices.HasAnyObservation then PaperExecution.Resting else PaperExecution.NoMarketData

    // Every touch comes from the observed envelope. Only an adjusted price
    // needs an additional envelope check.
    let inline private market (touch: Nullable<decimal>) =
        if touch.HasValue then PaperExecution.Fill touch.Value else PaperExecution.NoMarketData

    let inline private atLimit isBuy (limit: Nullable<decimal>) (touch: Nullable<decimal>) prices =
        if not limit.HasValue || limit.Value <= 0m then PaperExecution.NoMarketData
        elif not touch.HasValue then wait prices
        elif (if isBuy then touch.Value <= limit.Value else touch.Value >= limit.Value) then
            PaperExecution.Fill touch.Value
        else PaperExecution.Resting

    let Evaluate (side: OrderSide, orderType: OrderType, limit: Nullable<decimal>, stop: Nullable<decimal>,
                  previouslyTriggered, prices: PaperPrices) =
        let touch = prices.Touch side
        let isBuy = side = OrderSide.Buy
        match orderType with
        | OrderType.Market -> struct (market touch, false)
        | OrderType.Limit -> struct (atLimit isBuy limit touch prices, false)
        | OrderType.StopMarket | OrderType.StopLimit ->
            let kind = if orderType = OrderType.StopMarket then FillOrderKind.StopMarket else FillOrderKind.StopLimit
            let validStop = if stop.HasValue && stop.Value > 0m then stop else Nullable()
            let observation = if previouslyTriggered || not validStop.HasValue then Nullable() else prices.Trigger side
            let trigger = FillRules.ResolveTrigger(kind, isBuy, previouslyTriggered, validStop, observation)
            let action =
                match trigger.Action with
                | FillAction.Resting -> wait prices
                | FillAction.Market -> market touch
                | FillAction.Limit -> atLimit isBuy limit touch prices
            struct (action, trigger.IsTriggered)
        | _ -> struct (PaperExecution.NoMarketData, previouslyTriggered)
