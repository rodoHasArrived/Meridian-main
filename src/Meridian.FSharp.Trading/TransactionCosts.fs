namespace Meridian.FSharp.Trading

open System

[<Struct; RequireQualifiedAccess>]
type CommissionRate =
    | PerUnit of Rate: decimal
    | BasisPoints of Rate: decimal
    | Fixed of Rate: decimal

[<Struct>]
type PaperCharges =
    { Commission: decimal
      Fees: decimal
      SlippageCost: decimal
      SpreadCost: decimal }

/// Explicit costs are cash charges. Spread is implicit in the fill and must
/// never be deducted a second time. The adapter owns the schedule and version.
module TransactionCosts =
    [<Measure>] type private units
    [<Measure>] type private cash
    [<Measure>] type private bps

    let private charge (principal: decimal<cash>) (rate: decimal<bps>) =
        try principal * rate / 10_000m<bps>
        with :? OverflowException -> principal * (rate / 10_000m<bps>)

    let private cents (amount: decimal<cash>) =
        Decimal.Round(decimal amount, 2, MidpointRounding.AwayFromZero)

    let inline private perUnit (size: decimal<units>) rate =
        size * LanguagePrimitives.DecimalWithMeasure<cash/units> rate

    let private scaleContract size price factor =
        try perUnit size price * factor
        with :? OverflowException when factor < 1m -> perUnit (size * factor) price

    // The default multiplier is exactly 1m. Keep any explicit decimal scale
    // (e.g. 1.00m) in the charge evidence by applying that multiplier as given.
    let inline private scaled size price (factor: decimal) =
        if factor.Scale = 0uy && factor = 1m then perUnit size price
        else scaleContract size price factor

    let inline private bounded (raw: decimal<cash>) minimum maximum =
        min maximum (max minimum (decimal raw))

    /// Replay charges the order minimum even at a zero per-unit rate unless
    /// the user chose a free schedule. Keep full precision for cumulative
    /// orders and convert a basis-point rate before multiplying the notional.
    let ReplayCommission (quantity: int64, price, commissionRate, minimum, maximum) =
        let size = LanguagePrimitives.DecimalWithMeasure<units> (decimal (abs quantity))
        match commissionRate with
        | CommissionRate.PerUnit rate -> bounded (perUnit size rate) minimum maximum
        | CommissionRate.BasisPoints rate ->
            let fraction = LanguagePrimitives.DecimalWithMeasure<bps> rate / 10_000m<bps>
            bounded (perUnit size price * fraction) minimum maximum
        | CommissionRate.Fixed amount -> amount

    let Paper (quantity: decimal, price: decimal, midpoint: Nullable<decimal>, multiplier,
               commissionRate, minimum, maximum: Nullable<decimal>, fixedFee, feeBps, slippageBps) =
        if quantity = 0m || price <= 0m then Unchecked.defaultof<PaperCharges>
        else
            let size = LanguagePrimitives.DecimalWithMeasure<units> (abs quantity)
            let factor = if multiplier > 0m then multiplier else 1m
            let principal = scaled size price factor
            let raw =
                match commissionRate with
                | CommissionRate.PerUnit rate -> perUnit size rate
                | CommissionRate.BasisPoints rate ->
                    if rate <= 0m then 0m<cash>
                    else charge principal (LanguagePrimitives.DecimalWithMeasure<bps> rate)
                | CommissionRate.Fixed amount -> LanguagePrimitives.DecimalWithMeasure<cash> amount
            // Explicitly free execution must stay free even with a minimum.
            let commission =
                if raw <= 0m<cash> then 0m
                else max 0m (bounded raw minimum (maximum.GetValueOrDefault Decimal.MaxValue))
            let fees =
                let flat = LanguagePrimitives.DecimalWithMeasure<cash> (max 0m fixedFee)
                if feeBps <= 0m then flat
                else flat + charge principal (LanguagePrimitives.DecimalWithMeasure<bps> feeBps)
            let spread =
                if midpoint.HasValue && midpoint.Value > 0m then
                    scaled size (abs (price - midpoint.Value)) factor
                else 0m<cash>
            { Commission = cents (LanguagePrimitives.DecimalWithMeasure<cash> commission)
              Fees = cents fees
              SlippageCost =
                  if slippageBps <= 0m then 0m
                  else cents (charge principal (LanguagePrimitives.DecimalWithMeasure<bps> slippageBps))
              SpreadCost = cents spread }
