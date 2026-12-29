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
    // Multiplication can round up across a whole-share boundary before
    // truncation. Use integer coefficients when 96 bits may not suffice.
    let private coefficient (value: decimal) =
        let bits = Decimal.GetBits(value)
        (bigint (uint32 bits[2]) <<< 64) + (bigint (uint32 bits[1]) <<< 32) + bigint (uint32 bits[0])

    let ParticipationCapacity (volume: decimal, rate: decimal) =
        let capped = min 1m rate
        if volume <= 0m || capped <= 0m then 0L
        else
            let scale = int volume.Scale + int capped.Scale
            if volume <= decimal Int64.MaxValue && scale <= 9 then
                int64 (volume * capped)
            else
                let whole = coefficient volume * coefficient capped / System.Numerics.BigInteger.Pow(10I, scale)
                int64 (min (bigint Int64.MaxValue) whole)

    /// A zero rate removes the volume cap but still needs a bar that traded:
    /// a bar with no volume fills nothing, capped or not (backtesting-009).
    /// The shared volume budget still applies.
    let BarQuantityExact (remaining: int64, volume: decimal, available: int64, rate, allowPartial) =
        let capacity =
            if volume <= 0m then 0L
            elif rate <= 0m then remaining
            else ParticipationCapacity(volume, rate)
        let proposed = min remaining (min capacity available)
        if proposed <= 0L || (proposed < remaining && not allowPartial) then 0L else proposed

    let BarQuantity (remaining, volume: int64, available, rate, allowPartial) =
        BarQuantityExact(remaining, decimal volume, available, rate, allowPartial)

    let VisibleQuantity (size: decimal, queueAhead) =
        let whole = Decimal.Truncate(size)
        if whole <= 0m || queueAhead >= 1m then 0L
        else
            let reserved = if queueAhead <= 0m then 0m else Decimal.Ceiling(whole * queueAhead)
            int64 (min (decimal Int64.MaxValue) (whole - reserved))

    /// Bounded square-root impact keeps even thin-bar sells above zero before rounding.
    let MaxImpactFraction = 0.5m

    let PlanImpactExact (quantity: int64, volume: decimal, coefficient, maxSlices: int) =
        if volume <= 0m || quantity <= 0L then
            { Quantity = 0L; Slices = 0; Fraction = 0m }
        else
            // A tiny positive denominator can exceed decimal range before the
            // square root. In that case the slice count already reaches its cap.
            let overflow = volume < 1m && decimal quantity > Decimal.MaxValue * volume
            let participation = if overflow then Decimal.MaxValue else decimal quantity / volume
            let ratio = if overflow then float quantity / float volume else float participation
            let root = decimal (sqrt ratio)
            let fraction =
                if coefficient <= 0m then 0m
                elif root > 1m && coefficient >= MaxImpactFraction / root then MaxImpactFraction
                else min MaxImpactFraction (coefficient * root)
            let count =
                if participation <= 0.05m then 1
                elif participation >= decimal (max 1 maxSlices) then max 1 maxSlices
                else int (min (decimal (max 1 maxSlices)) (Decimal.Ceiling(participation * 10m)))
            { Quantity = quantity; Slices = count; Fraction = fraction }

    let PlanImpact (quantity, volume: int64, coefficient, maxSlices) =
        PlanImpactExact(quantity, decimal volume, coefficient, maxSlices)
