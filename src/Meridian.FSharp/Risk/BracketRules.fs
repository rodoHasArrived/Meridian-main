namespace Meridian.FSharp.Risk

open System
open Meridian.Execution.Sdk

/// Each case identifies the reference to obtain. A stop limit is relative to its
/// trigger, including when that trigger is missing and the price cannot be measured.
[<Struct; RequireQualifiedAccess>]
type BracketCheck =
    | Inverted of Profit: decimal * Stop: decimal
    | StopTrigger of Price: decimal
    | StopLimit of Price: decimal * StopReference: Nullable<decimal>
    | TakeProfit of Price: decimal

module BracketRules =
    /// A structural inversion needs no price feed. Check an immediately executable
    /// trigger before its limit, and both before a distant take-profit. These are exit
    /// checks only. They do not independently reserve portfolio exposure.
    let Plan (request: OrderRequest, maximum: decimal) =
        if maximum <= 0m || isNull request.Metadata
           || (not (isNull request.Legs) && request.Legs.Count > 0) then
            Array.empty
        else
            let profit = BracketOrderMetadata.TryReadTakeProfitLimit request.Metadata
            let stop = BracketOrderMetadata.TryReadStopLossStop request.Metadata
            let limit = BracketOrderMetadata.TryReadStopLossLimit request.Metadata
            let positive (value: Nullable<decimal>) = value.GetValueOrDefault() > 0m
            let inverted =
                positive profit && positive stop &&
                (if request.Side = OrderSide.Buy then profit.Value <= stop.Value else profit.Value >= stop.Value)
            if inverted then [| BracketCheck.Inverted(profit.Value, stop.Value) |]
            else
                [| if positive stop then BracketCheck.StopTrigger stop.Value
                   if positive limit then BracketCheck.StopLimit(limit.Value, stop)
                   if positive profit then BracketCheck.TakeProfit profit.Value |]

    let Evaluate (check, symbol, childSide, reference, maximum) =
        match check with
        | BracketCheck.StopTrigger price -> RiskRules.triggerBand symbol childSide price reference maximum
        | BracketCheck.StopLimit (price, _)
        | BracketCheck.TakeProfit price -> RiskRules.limitBand symbol childSide price reference maximum
        | BracketCheck.Inverted _ -> invalidArg "check" "Inverted brackets have no market reference."
