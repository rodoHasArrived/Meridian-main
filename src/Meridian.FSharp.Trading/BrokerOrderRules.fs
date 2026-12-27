namespace Meridian.FSharp.Trading

open System
open Meridian.Execution.Sdk

/// Account validation, journalling, and committing the new state belong to the OMS.
[<Struct; RequireQualifiedAccess>]
type BrokerReportChange =
    | Ignore
    | BindAccount
    | Update of Status: OrderStatus * Quantity: decimal * FilledQuantity: decimal * AverageFillPrice: Nullable<decimal>

[<Struct; RequireQualifiedAccess>]
type FillDelta =
    | NoFill
    | Book of CumulativeQuantity: decimal * Quantity: decimal * ReportType: ExecutionReportType * Status: OrderStatus

[<Struct; RequireQualifiedAccess>]
type IncrementPrice =
    | Unchanged
    | MissingEconomics
    | ContradictoryEconomics
    | Derived of Price: decimal

/// A report describes cumulative executions. It cannot grant permission to resize an order.
module BrokerOrderRules =
    let HasCumulativeFillEvidence (report: ExecutionReport) =
        report.FilledQuantity > 0m && report.FillPrice.HasValue

    let private explicitFill status =
        status = OrderStatus.Filled || status = OrderStatus.PartiallyFilled

    let private sameInstrument (current: OrderState) (report: ExecutionReport) =
        current.Side = report.Side && String.Equals(current.Symbol, report.Symbol, StringComparison.OrdinalIgnoreCase)

    let ReportsFill (report: ExecutionReport) =
        explicitFill report.OrderStatus || HasCumulativeFillEvidence report

    /// Only a matching execution can advance an order's watermark.
    /// Explicit fill reports retain the durable unpriced-fill reconciliation path.
    /// A status acknowledgement alone needs positive economics to prove an advance.
    let CanApplyAdvance (current: OrderState, report: ExecutionReport) =
        let matches = sameInstrument current report
        let priced = report.FillPrice.GetValueOrDefault() > 0m
        // Apply ignores unrelated terminal reports and only binds account evidence
        // when they are unpriced. A late priced execution still needs the local ID.
        let ignored = OrderStatusFacts.IsTerminal current.Status && (not matches || not priced)
        if report.FilledQuantity <= current.FilledQuantity || ignored then true
        else
            let localId = if isNull report.ClientOrderId then report.OrderId else report.ClientOrderId
            (explicitFill report.OrderStatus || priced) && matches &&
            String.Equals(current.OrderId, localId, StringComparison.Ordinal)

    /// A broker lookup always quotes a cumulative average. Stream and submission
    /// reports declare the convention explicitly. Derive the price of the new
    /// quantity before weighting it with fills already booked.
    let ResolveIncrementPrice (prior: OrderState, report: ExecutionReport, isLookup: bool) =
        let previous = prior.FilledQuantity
        let cumulative = report.FilledQuantity
        if (not isLookup && not report.FillPriceIsCumulativeAverage) || previous <= 0m || cumulative <= previous then
            IncrementPrice.Unchanged
        elif report.FillPrice.GetValueOrDefault() <= 0m || prior.AverageFillPrice.GetValueOrDefault() <= 0m then
            IncrementPrice.MissingEconomics
        else
            let value = cumulative * report.FillPrice.Value - previous * prior.AverageFillPrice.Value
            let price = value / (cumulative - previous)
            if price <= 0m then IncrementPrice.ContradictoryEconomics
            else IncrementPrice.Derived price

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
            if not (sameInstrument current report) then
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

    /// Downstream consumers book discrete trades. A local amendment may have capped
    /// the broker's cumulative report, so only the accepted advance can be booked.
    /// A status or modification report can carry an execution as well.
    let Increment (report: ExecutionReport, previous: decimal, accepted: Nullable<decimal>) =
        let cumulative = if accepted.HasValue then accepted.Value else report.FilledQuantity
        let quantity = cumulative - previous
        if quantity <= 0m then FillDelta.NoFill
        else
            match report.ReportType with
            | ExecutionReportType.Fill | ExecutionReportType.PartialFill ->
                FillDelta.Book(cumulative, quantity, report.ReportType, report.OrderStatus)
            | _ when report.OrderQuantity > 0m && cumulative >= report.OrderQuantity ->
                FillDelta.Book(cumulative, quantity, ExecutionReportType.Fill, OrderStatus.Filled)
            | _ ->
                FillDelta.Book(cumulative, quantity, ExecutionReportType.PartialFill, OrderStatus.PartiallyFilled)
