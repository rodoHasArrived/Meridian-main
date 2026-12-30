namespace Meridian.FSharp.Ledger

open System

/// Unversioned disposals keep their original final-residual convention. Average
/// cost always uses pooled proceeds, including when replaying unversioned history.
[<RequireQualifiedAccess>]
type ReliefPricing =
    | LegacyDiscrete
    | Discrete
    | AverageCost of unitCost: decimal

/// Exact basis is supplied only for a slice that closes its lot.
[<Struct>]
type ReliefSlice =
    { Quantity: decimal
      UnitCost: decimal
      ExactBasis: Nullable<decimal> }

[<Struct>]
type PricedParcel =
    { Quantity: decimal
      CostBasis: decimal
      UnitCost: decimal }

[<RequireQualifiedAccess>]
module TaxLotRelief =
    let Round (amount: decimal, decimals: int) =
        Decimal.Round(amount, decimals, MidpointRounding.AwayFromZero)

    /// The pool includes all effective lots, even those not consumed by this sale.
    let AverageUnitCost (lots: seq<'Lot>, quantity: Func<'Lot, decimal>, unitCost: Func<'Lot, decimal>) =
        let total = lots |> Seq.sumBy quantity.Invoke
        if total <= 0m then Nullable()
        else
            let cost = lots |> Seq.sumBy (fun lot -> quantity.Invoke lot * unitCost.Invoke lot)
            Nullable(cost / total)

    let private discreteBasis decimals (slice: ReliefSlice) =
        if slice.ExactBasis.HasValue then
            let basis = slice.ExactBasis.Value
            { Quantity = slice.Quantity; CostBasis = basis; UnitCost = basis / slice.Quantity }
        else
            { Quantity = slice.Quantity
              CostBasis = Round(slice.Quantity * slice.UnitCost, decimals)
              UnitCost = slice.UnitCost }

    let Price (slices: ReliefSlice array, pricing, decimals) =
        match pricing with
        | ReliefPricing.AverageCost cost when not (slices |> Array.forall (fun s -> s.ExactBasis.HasValue)) ->
            let quantity = slices |> Array.sumBy (fun s -> s.Quantity)
            let target = Round(quantity * cost, decimals)
            let mutable allocated = 0m
            slices |> Array.mapi (fun i slice ->
                let remaining = target - allocated
                let basis =
                    if i = slices.Length - 1 then remaining
                    else
                        let amount = Math.Min(remaining, Round(slice.Quantity * cost, decimals))
                        allocated <- allocated + amount
                        amount
                { Quantity = slice.Quantity
                  CostBasis = basis
                  UnitCost = if slice.Quantity = 0m then cost else basis / slice.Quantity })
        // A fully booked pool retains each exact basis without re-rounding.
        | ReliefPricing.AverageCost _
        | ReliefPricing.Discrete
        | ReliefPricing.LegacyDiscrete -> Array.map (discreteBasis decimals) slices

    let private legacy (parcels: PricedParcel array) price (total: decimal) decimals =
        let mutable remaining = total
        parcels |> Array.mapi (fun i parcel ->
            let amount =
                if i = parcels.Length - 1 then remaining
                else Math.Min(remaining, Round(parcel.Quantity * price, decimals))
            remaining <- remaining - amount
            amount)

    let private discrete (parcels: PricedParcel array) price total decimals =
        // Reserve enough for later gains and cap each loss at its basis. Rounding
        // can erase a sub-cent result but must never reverse its economic sign.
        let minimum p = if price >= p.UnitCost then p.CostBasis else 0m
        let maximum p = if price <= p.UnitCost then p.CostBasis else total
        let mutable lowerTotal = Array.sumBy minimum parcels
        let mutable upperTotal = Array.sumBy maximum parcels
        if total < lowerTotal || total > upperTotal then
            invalidOp "Rounded proceeds and lot bases cannot preserve every parcel's economic result sign."

        let mutable remaining = total
        parcels |> Array.map (fun parcel ->
            let low, high = minimum parcel, maximum parcel
            lowerTotal <- lowerTotal - low
            upperTotal <- upperTotal - high
            let lower = Math.Max(low, remaining - upperTotal)
            let upper = Math.Min(high, remaining - lowerTotal)
            let amount = Math.Clamp(Round(parcel.Quantity * price, decimals), lower, upper)
            remaining <- remaining - amount
            amount)

    let private pooled (parcels: PricedParcel array) (total: decimal) decimals =
        // Allocate the pool's net result so independent residuals cannot invent a loss.
        let mutable remainingBasis = parcels |> Array.sumBy (fun p -> p.CostBasis)
        let result = total - remainingBasis
        let magnitude = Math.Abs result
        let mutable remaining = magnitude
        let quantity = parcels |> Array.sumBy (fun p -> p.Quantity)
        parcels |> Array.mapi (fun i parcel ->
            remainingBasis <- remainingBasis - parcel.CostBasis
            let share =
                if i = parcels.Length - 1 then remaining
                else Math.Min(remaining, Round(magnitude * (parcel.Quantity / quantity), decimals))
            let amount =
                if result >= 0m then share
                else
                    // Future parcels must have enough basis to absorb the residual.
                    Math.Clamp(share, Math.Max(0m, remaining - remainingBasis), Math.Min(remaining, parcel.CostBasis))
            remaining <- remaining - amount
            parcel.CostBasis + (if result < 0m then -amount else amount))

    let AllocateProceeds (parcels, pricing, salePrice, total, decimals) =
        match pricing with
        | ReliefPricing.LegacyDiscrete -> legacy parcels salePrice total decimals
        | ReliefPricing.Discrete -> discrete parcels salePrice total decimals
        | ReliefPricing.AverageCost _ -> pooled parcels total decimals
