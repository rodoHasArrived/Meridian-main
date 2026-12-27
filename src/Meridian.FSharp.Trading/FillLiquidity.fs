namespace Meridian.FSharp.Trading

open System

/// Amounts are unsigned here. The adapter applies the order side when booking.
[<Struct>]
type ImpactPlan =
    { Quantity: int64
      Slices: int
      Fraction: decimal }
    member this.QuantityAt(index: int) =
        if index < 0 || index >= this.Slices then invalidArg (nameof index) "Invalid impact slice."
        if this.Slices = 1 then this.Quantity
        else
            let count = int64 this.Slices
            this.Quantity / count + (if int64 index < this.Quantity % count then 1L else 0L)

    member this.PriceAt(index: int, isBuy, price, bound, tick) =
        if index < 0 || index >= this.Slices then invalidArg (nameof index) "Invalid impact slice."
        let impact =
            if this.Slices = 1 then this.Fraction
            else this.Fraction * (decimal (index + 1) / decimal this.Slices)
        try
            let adjusted = price * (if isBuy then 1m + impact else 1m - impact)
            FillPricing.impactPrice isBuy bound adjusted tick
        with :? OverflowException -> FillPriceDecision.Rejected PricingIssue.Unrepresentable

module FillLiquidity =
    /// A zero rate removes the volume cap but still needs a bar that traded:
    /// a bar with no volume fills nothing, capped or not (backtesting-009).
    /// The shared volume budget still applies.
    let BarQuantity (remaining: int64, volume: int64, available: int64, rate, allowPartial) =
        let capacity =
            if volume <= 0L then 0L
            elif rate <= 0m then remaining
            else int64 (decimal volume * min 1m rate)
        let proposed = min remaining (min capacity available)
        if proposed <= 0L || (proposed < remaining && not allowPartial) then 0L else proposed

    let VisibleQuantity (size: decimal, queueAhead) =
        let whole = Decimal.Truncate(size)
        if whole <= 0m || queueAhead >= 1m then 0L
        else
            let reserved = if queueAhead <= 0m then 0m else Decimal.Ceiling(whole * queueAhead)
            int64 (min (decimal Int64.MaxValue) (whole - reserved))

    /// Bounded square-root impact keeps even thin-bar sells above zero before rounding.
    let MaxImpactFraction = 0.5m

    let PlanImpact (quantity: int64, volume: int64, coefficient, maxSlices: int) =
        if volume <= 0L || quantity <= 0L then
            { Quantity = 0L; Slices = 0; Fraction = 0m }
        else
            let participation = decimal quantity / decimal volume
            let root = decimal (sqrt (float participation))
            let fraction =
                if coefficient <= 0m then 0m
                elif root > 1m && coefficient >= MaxImpactFraction / root then MaxImpactFraction
                else min MaxImpactFraction (coefficient * root)
            let count =
                if participation <= 0.05m then 1
                else int (min (decimal (max 1 maxSlices)) (Decimal.Ceiling(participation * 10m)))
            { Quantity = quantity; Slices = count; Fraction = fraction }
