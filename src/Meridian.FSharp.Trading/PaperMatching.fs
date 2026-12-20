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
    let Evaluate (side: OrderSide, orderType: OrderType, limit: Nullable<decimal>, stop: Nullable<decimal>,
                  previouslyTriggered, hasObservation, triggerPrice: Nullable<decimal>, touch: Nullable<decimal>) =
        let isBuy = side = OrderSide.Buy
        let wait = if hasObservation then PaperExecution.Resting else PaperExecution.NoMarketData
        let market () =
            if touch.HasValue then PaperExecution.Fill touch.Value else PaperExecution.NoMarketData
        let atLimit () =
            if not limit.HasValue || limit.Value <= 0m then PaperExecution.NoMarketData
            elif not touch.HasValue then wait
            elif (if isBuy then touch.Value <= limit.Value else touch.Value >= limit.Value) then
                PaperExecution.Fill touch.Value
            else PaperExecution.Resting

        match orderType with
        | OrderType.Market -> struct (market (), false)
        | OrderType.Limit -> struct (atLimit (), false)
        | OrderType.StopMarket | OrderType.StopLimit ->
            let kind = if orderType = OrderType.StopMarket then FillOrderKind.StopMarket else FillOrderKind.StopLimit
            let validStop = if stop.HasValue && stop.Value > 0m then stop else Nullable()
            let trigger = FillRules.ResolveTrigger(kind, isBuy, previouslyTriggered, validStop, triggerPrice)
            let action =
                match trigger.Action with
                | FillAction.Resting -> wait
                | FillAction.Market -> market ()
                | FillAction.Limit -> atLimit ()
            struct (action, trigger.IsTriggered)
        | _ -> struct (PaperExecution.NoMarketData, previouslyTriggered)
