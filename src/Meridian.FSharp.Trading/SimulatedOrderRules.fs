namespace Meridian.FSharp.Trading

open System

/// Day and good-till-cancelled orders both rest between executable observations.
/// Session expiry is a separate engine event.
[<RequireQualifiedAccess>]
type FillDuration =
    | Resting
    | ImmediateOrCancel
    | FillOrKill
    member this.AllowsPartialFill(requested) = requested && this <> FillDuration.FillOrKill

[<RequireQualifiedAccess>]
type AttemptOutcome =
    | Unchanged
    | PartiallyFilled
    | Filled
    | Cancelled
    member this.RemoveOrder = this = AttemptOutcome.Filled || this = AttemptOutcome.Cancelled

[<Struct>]
type BracketExits =
    { Quantity: int64
      TakeProfit: Nullable<decimal>
      StopLoss: Nullable<decimal> }
    member this.IsPair = this.TakeProfit.HasValue && this.StopLoss.HasValue

[<Struct; RequireQualifiedAccess>]
type SiblingChange =
    | Keep
    | Cancel
    | Resize of TotalQuantity: int64

module SimulatedOrderRules =
    /// Apply the same transition to the proposed fills and to the executions the account
    /// actually admitted. A rejected candidate still spends an immediate order's attempt.
    let AfterAttempt (duration: FillDuration, remaining: int64, executed: int64,
                      attempted: bool, endedByModel: bool) =
        if executed <> 0L && abs executed >= remaining then AttemptOutcome.Filled
        elif endedByModel || (attempted && duration <> FillDuration.Resting) then AttemptOutcome.Cancelled
        elif executed <> 0L then AttemptOutcome.PartiallyFilled
        else AttemptOutcome.Unchanged

    /// Each admitted parent fill, including a partial fill, protects only its own increment.
    let PlanExits (isChild, filled: int64, takeProfit: Nullable<decimal>, stopLoss: Nullable<decimal>) =
        if isChild || filled = 0L || not (takeProfit.HasValue || stopLoss.HasValue) then
            { Quantity = 0L; TakeProfit = Nullable(); StopLoss = Nullable() }
        else
            { Quantity = -filled; TakeProfit = takeProfit; StopLoss = stopLoss }

    /// Reduce the outstanding amount, never the sibling's historical executions. Cancelling
    /// keeps the original quantity for audit. Identifiers are compared before doing arithmetic.
    let ReconcileSibling (filledId: Guid, group: Guid, increment: int64, siblingId: Guid,
                          siblingGroup: Nullable<Guid>, quantity: int64, filled: int64) =
        if increment = 0L || filledId = siblingId || not siblingGroup.HasValue || siblingGroup.Value <> group then
            SiblingChange.Keep
        else
            let remaining = max 0L (abs quantity - abs filled)
            let reduction = abs increment
            if reduction >= remaining then SiblingChange.Cancel
            elif quantity < 0L then SiblingChange.Resize (quantity + reduction)
            else SiblingChange.Resize (quantity - reduction)
