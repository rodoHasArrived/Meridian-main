namespace Meridian.FSharp.Trading

open System

/// A limit constrains both the observed price and the final price. A conservative
/// stop-market protects the trigger only on the bar on which it first fires.
[<Struct; RequireQualifiedAccess>]
type PriceConstraint =
    | Market
    | Limit of Bound: decimal
    | Stop of Bound: decimal

[<RequireQualifiedAccess>]
type PricingIssue =
    | NonPositive
    | InvalidBound
    | InvalidSlippage
    | LimitViolation
    | StopViolation
    | OutsideObservation
    | Unrepresentable

/// A replay can decline a candidate. Paper execution may retain an already
/// admitted observation when its optional tick adjustment would be unsafe.
[<Struct; RequireQualifiedAccess>]
type FillPriceDecision =
    | Rejected of Issue: PricingIssue
    | Accepted of Price: decimal
    | Retained of Price: decimal * Issue: PricingIssue
    member this.ExecutablePrice =
        match this with
        | FillPriceDecision.Rejected _ -> Nullable()
        | FillPriceDecision.Accepted value
        | FillPriceDecision.Retained (value, _) -> Nullable value

module FillPricing =
    [<Measure>] type private quote
    [<Measure>] type private bps

    let inline private check isBuy bound price =
        if price <= 0m then ValueSome PricingIssue.NonPositive
        else
            match bound with
            | PriceConstraint.Limit limit when limit <= 0m -> ValueSome PricingIssue.InvalidBound
            | PriceConstraint.Limit limit when (if isBuy then price > limit else price < limit) ->
                ValueSome PricingIssue.LimitViolation
            | PriceConstraint.Stop stop when stop <= 0m -> ValueSome PricingIssue.InvalidBound
            | PriceConstraint.Stop stop when (if isBuy then price < stop else price > stop) ->
                ValueSome PricingIssue.StopViolation
            | _ -> ValueNone

    // Work with distances to the adjacent ticks. Dividing a large price by a
    // tiny increment can overflow even when the price is already on the grid.
    let private nearest isBuy bound tiesAway (price: decimal) (tick: decimal) remainder =
        let lower = price - remainder
        let up = tick - remainder
        let roundUp =
            match bound with
            | PriceConstraint.Stop stop when isBuy && lower < stop -> true
            | PriceConstraint.Stop stop when not isBuy && up > stop - price -> false
            | _ ->
                remainder > up ||
                (remainder = up && (tiesAway || (lower / tick) % 2m <> 0m))
        Decimal.Round((if roundUp then price + up else lower), int tick.Scale)

    // Keep the tick's decimal scale for serialized replay evidence. Subtracting
    // the tick from itself gives zero at that scale without a large division.
    let private aligned (price: decimal) (tick: decimal) =
        if price.Scale = tick.Scale then price
        elif price.Scale > tick.Scale then Decimal.Round(price, int tick.Scale)
        else price + (tick - tick)

    let private validate isBuy bound (low: Nullable<decimal>) (high: Nullable<decimal>) candidate =
        match check isBuy bound candidate with
        | ValueNone when (low.HasValue && candidate < low.Value) || (high.HasValue && candidate > high.Value) ->
            ValueSome PricingIssue.OutsideObservation
        | issue -> issue

    let private unsafeAdjustment paper price issue =
        if paper then FillPriceDecision.Retained(price, issue)
        else FillPriceDecision.Rejected issue

    let private decide isBuy bound price tick paper low high =
        // Never use rounding to make a non-executable input executable.
        match validate isBuy bound low high price with
        | ValueSome issue -> FillPriceDecision.Rejected issue
        | ValueNone when tick <= 0m -> FillPriceDecision.Accepted price
        | ValueNone ->
            try
                let remainder = price % tick
                if remainder = 0m then FillPriceDecision.Accepted(aligned price tick)
                else
                    let rounded = nearest isBuy bound paper price tick remainder
                    match validate isBuy bound low high rounded with
                    | ValueSome issue -> unsafeAdjustment paper price issue
                    // An extreme price may absorb a sub-unit adjustment.
                    | ValueNone when rounded % tick <> 0m -> unsafeAdjustment paper price PricingIssue.Unrepresentable
                    | ValueNone -> FillPriceDecision.Accepted rounded
            with :? OverflowException -> unsafeAdjustment paper price PricingIssue.Unrepresentable

    /// Replay uses nearest, ties-to-even. An absent tick is represented by zero.
    let Replay (isBuy, bound, price, tick) =
        if tick > 0m then decide isBuy bound price tick false (Nullable()) (Nullable())
        else
            match check isBuy bound price with
            | ValueSome issue -> FillPriceDecision.Rejected issue
            | ValueNone -> FillPriceDecision.Accepted price

    /// Legacy impact prices without an instrument grid use four places.
    /// Keep decimal scale on previously retained calculations.
    let internal impactPrice isBuy bound price tick =
        if tick > 0m then Replay(isBuy, bound, price, tick)
        else
            match bound, check isBuy bound price with
            | _, ValueSome issue -> FillPriceDecision.Rejected issue
            | PriceConstraint.Stop _, _ -> Replay(isBuy, bound, price, 0.0001m)
            | _ ->
                let rounded = Decimal.Round(price, 4)
                if rounded = price then FillPriceDecision.Accepted rounded
                else Replay(isBuy, bound, rounded, 0m)

    /// Paper matching retains its away-from-zero half-tick convention.
    let Paper (isBuy, bound, price, tick, low, high) =
        decide isBuy bound price tick true low high

    let inline private slip isBuy (price: decimal<quote>) (basisPoints: decimal<bps>) =
        let cost = price * (basisPoints / 10_000m<bps>)
        if isBuy then price + cost else price - cost

    /// The slippage in basis points a market order is charged: the stated figure scaled up by the
    /// bar's range over its price. A zero multiplier charges exactly the stated figure.
    let SlippageRate (price: decimal, basisPoints: decimal, high: decimal, low: decimal, volatilityMultiplier: decimal) =
        if volatilityMultiplier = 0m || basisPoints = 0m then basisPoints
        else basisPoints * (1m + (high - low) / price * volatilityMultiplier)

    /// Pass zero volatility multiplier for fixed slippage. The model charges
    /// slippage on market orders only, before any impact or tick adjustment.
    let ApplySlippage (isBuy, price, basisPoints, high, low, volatilityMultiplier) =
        if price <= 0m then FillPriceDecision.Rejected PricingIssue.NonPositive
        elif basisPoints < 0m || basisPoints > 10_000m || volatilityMultiplier < 0m ||
             (volatilityMultiplier > 0m && high < low) then FillPriceDecision.Rejected PricingIssue.InvalidSlippage
        else
            try
                let rate = SlippageRate(price, basisPoints, high, low, volatilityMultiplier)
                let adjusted =
                    slip isBuy (LanguagePrimitives.DecimalWithMeasure<quote> price)
                        (LanguagePrimitives.DecimalWithMeasure<bps> rate) |> decimal
                if adjusted <= 0m then FillPriceDecision.Rejected PricingIssue.NonPositive
                else FillPriceDecision.Accepted adjusted
            with :? OverflowException -> FillPriceDecision.Rejected PricingIssue.Unrepresentable
