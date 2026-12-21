namespace Meridian.FSharp.Ledger

/// Backtests attribute entry and exit fees to lots. Paper books charge the fee once
/// on the closing side of a reversal before opening the residual.
[<RequireQualifiedAccess>]
type CommissionAllocation =
    | Proportional
    | ClosingLegFirst

/// Executions are signed. Each posting leg is a positive magnitude. On a reversal
/// only the residual opens a new position, after closing the existing lots.
[<Struct>]
type FillAllocation =
    { Execution: decimal
      ClosingQuantity: decimal
      Commission: decimal
      ClosingCommission: decimal }
    member this.OpeningCommission = this.Commission - this.ClosingCommission
    member this.SignedOpening =
        if this.Execution > 0m then this.Execution - this.ClosingQuantity
        else this.Execution + this.ClosingQuantity
    member this.OpenLong = max 0m this.SignedOpening
    member this.OpenShort = max 0m (-this.SignedOpening)
    member this.CloseLong = if this.Execution < 0m then this.ClosingQuantity else 0m
    member this.CoverShort = if this.Execution > 0m then this.ClosingQuantity else 0m
    member this.IsReversal = this.ClosingQuantity > 0m && abs this.Execution > this.ClosingQuantity

[<RequireQualifiedAccess>]
module TradeAccounting =
    /// Pro rata for a validated partial quantity. Keep multiplication before
    /// division to retain the precision of previously recorded relief slices.
    let PartialBasis (amount: decimal, quantity: decimal, available: decimal) =
        amount * quantity / available

    /// Take the last slice exactly so repeated pro-rata allocation conserves the
    /// original amount, including any remainder at decimal precision.
    let AllocateSlice (amount: decimal, quantity: decimal, available: decimal) =
        if quantity = available then amount else PartialBasis(amount, quantity, available)

    /// The caller has already checked every planned quantity is positive.
    let MatchesAvailability (quantity: decimal, available: decimal, closes: bool) =
        if closes then quantity = available else quantity < available

    /// Preserve the order of decimal operations used in retained parcels. When that
    /// order would lose basis, use the exact remainder or reject the unrepresentable plan.
    let FinalPoolParcel (last: decimal, target: decimal, beforeLast: decimal) =
        let candidate =
            if last > System.Decimal.MaxValue - target then target - beforeLast
            else last + target - (beforeLast + last)
        if beforeLast + candidate = target then candidate
        else
            let residual = target - beforeLast
            if beforeLast + residual <> target then
                invalidOp "Pooled basis cannot be conserved at decimal precision."
            residual

    /// Split the execution before any lots, cash or journals are changed. Decimal
    /// quantities retain fractional units, including fractional short covers.
    let AllocateFill (position: decimal, execution: decimal, commission: decimal, policy) =
        let quantity = abs execution
        let closing =
            if sign position <> sign execution then min (abs position) quantity else 0m
        let closingCommission =
            if closing = 0m then 0m
            else
                match policy with
                | CommissionAllocation.Proportional -> AllocateSlice(commission, closing, quantity)
                | CommissionAllocation.ClosingLegFirst -> commission
        { Execution = execution
          ClosingQuantity = closing
          Commission = commission
          ClosingCommission = closingCommission }

    /// Values already use the instrument's settlement units. Commissions and financing
    /// are separate postings and never part of gross realized trading profit.
    let RealizedPnl (isShort, grossValue: decimal, carryingValue: decimal) =
        if isShort then carryingValue - grossValue else grossValue - carryingValue
