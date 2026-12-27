namespace Meridian.FSharp.Ledger

open System

[<Struct>]
type SplitPosition =
    { Quantity: decimal
      UnitBasis: decimal
      RetainedBasis: Nullable<decimal> }

[<Struct>]
type AdjustedBar =
    { Open: decimal
      High: decimal
      Low: decimal
      Close: decimal
      Volume: int64 }

/// The caller establishes the effective event set, entitlement dates, raw price
/// basis and ledger identity. This layer supplies the corresponding economics.
[<RequireQualifiedAccess>]
module CorporateActions =
    let private requireRatio ratio =
        if ratio <= 0m then invalidArg (nameof ratio) "Split ratios must be positive."

    let Split (quantity: decimal, unitBasis: decimal, retainedBasis: Nullable<decimal>, ratio: decimal) =
        requireRatio ratio
        let adjusted = quantity * ratio
        if quantity <> 0m && adjusted = 0m then invalidOp "Split quantity below decimal precision."
        let basis =
            if retainedBasis.HasValue && adjusted <> 0m then retainedBasis.Value / abs adjusted
            else unitBasis / ratio
        { Quantity = adjusted; UnitBasis = basis; RetainedBasis = retainedBasis }

    /// Canonical replay currently admits whole long-share entitlements only.
    let SupportsWholeShareSplit (quantity: int64, ratio: decimal) =
        if quantity < 0L || ratio <= 0m then false
        else
            try
                let shares = decimal quantity * ratio
                shares <= decimal Int64.MaxValue && shares = Decimal.Truncate shares
            with :? OverflowException -> false

    let Dividend (signedQuantity: decimal, perShare: decimal) =
        if perShare < 0m then invalidArg (nameof perShare) "A cash dividend cannot be negative."
        signedQuantity * perShare

    /// Unusable references or distributions that consume the prior close do not
    /// supply a valid multiplicative historical adjustment.
    let DividendFactor (previousClose: Nullable<decimal>, distribution: decimal) =
        if not previousClose.HasValue || previousClose.Value <= 0m
           || distribution < 0m || distribution >= previousClose.Value then Nullable()
        else
            let factor = 1m - distribution / previousClose.Value
            if factor > 0m then Nullable factor else Nullable()

    /// Adjust raw OHLC prices for subsequent actions. Only splits change volume.
    let AdjustBar (opening: decimal, high: decimal, low: decimal, close: decimal,
                   volume: int64, splitDivisor: decimal, dividendFactor: decimal) =
        requireRatio splitDivisor
        if dividendFactor <= 0m || dividendFactor > 1m then
            invalidArg (nameof dividendFactor) "Expected a dividend adjustment in (0, 1]."
        let inline adjust amount = amount * dividendFactor / splitDivisor
        { Open = adjust opening
          High = adjust high
          Low = adjust low
          Close = adjust close
          Volume = Decimal.Round(decimal volume * splitDivisor, 0, MidpointRounding.AwayFromZero) |> Decimal.ToInt64 }
