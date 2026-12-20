namespace Meridian.FSharp.Trading

open System
open Meridian.Execution.Sdk

/// Account validation, journalling, and committing the new state belong to the OMS.
[<Struct; RequireQualifiedAccess>]
type BrokerReportChange =
    | Ignore
    | BindAccount
    | Update of Status: OrderStatus * Quantity: decimal * FilledQuantity: decimal * AverageFillPrice: Nullable<decimal>

/// A report describes cumulative executions. It cannot grant permission to resize an order.
module BrokerOrderRules =
    let private averagePrice (current: OrderState) filled (price: Nullable<decimal>) =
        let increment = filled - current.FilledQuantity
        if increment <= 0m || not price.HasValue then current.AverageFillPrice
        elif current.FilledQuantity = 0m || not current.AverageFillPrice.HasValue then price
        else
            let priorValue = current.FilledQuantity * current.AverageFillPrice.Value
            Nullable ((priorValue + increment * price.Value) / filled)

    let private workingStatus current reported filled =
        match reported with
        | OrderStatus.PendingNew | OrderStatus.Accepted when filled > 0m -> OrderStatus.PartiallyFilled
        | OrderStatus.PendingNew when current = OrderStatus.Accepted -> current
        | _ -> reported

    /// A terminal order can still receive a late execution, but can never reopen.
    /// For a pending amendment, only priced fills may use the higher local execution limit.
    let Apply (current: OrderState, report: ExecutionReport,
               authorizedModification: Nullable<decimal>, pendingLimit: Nullable<decimal>) =
        let priced = report.FillPrice.HasValue && report.FillPrice.Value > 0m
        let authorizedSize quantity =
            if priced && pendingLimit.HasValue && pendingLimit.Value > 0m then
                max quantity (min pendingLimit.Value report.FilledQuantity)
            else quantity

        let update status quantity filled =
            BrokerReportChange.Update(status, quantity, filled, averagePrice current filled report.FillPrice)

        if OrderStatusFacts.IsTerminal current.Status then
            if current.Side <> report.Side ||
               not (String.Equals(current.Symbol, report.Symbol, StringComparison.OrdinalIgnoreCase)) then
                BrokerReportChange.Ignore
            elif not priced || report.FilledQuantity <= current.FilledQuantity then
                // Late ownership evidence must not change the execution timestamp.
                BrokerReportChange.BindAccount
            else
                let quantity = authorizedSize current.Quantity
                let filled = min quantity report.FilledQuantity
                let status = if filled >= quantity then OrderStatus.Filled else current.Status
                update status quantity filled
        else
            let localSize =
                if report.ReportType = ExecutionReportType.Modified && report.OrderStatus <> OrderStatus.Rejected
                   && authorizedModification.HasValue && authorizedModification.Value > 0m then
                    max authorizedModification.Value current.FilledQuantity
                else current.Quantity
            let quantity = authorizedSize localSize
            let filled = min quantity (max report.FilledQuantity current.FilledQuantity)
            update (workingStatus current.Status report.OrderStatus filled) quantity filled
