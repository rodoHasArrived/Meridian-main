namespace Meridian.FSharp.Ledger

open System
open System.Collections.Generic

/// Unit quantities, local money and functional money cannot be interchanged in the calculation.
[<Measure>] type private Unit
[<Measure>] type private Local
[<Measure>] type private Functional

/// One open lot or net position with a stable account/instrument/lot key.
/// Basis and interest are signed total amounts. Accrued interest is separate from the clean mark.
[<Struct>]
type PositionMark =
    { Key: string
      Currency: string
      Quantity: decimal
      Multiplier: decimal
      LocalBasis: decimal
      FunctionalBasis: decimal
      ApprovedPrice: Nullable<decimal>
      FxRateToBase: Nullable<decimal>
      LocalAccruedInterest: decimal }

type MarkIssue =
    | InvalidPosition = 0
    | DuplicateKey = 1
    | MissingPrice = 2
    | InvalidPrice = 3
    | MissingFx = 4
    | InvalidFx = 5
    | InconsistentBasis = 6
    | ArithmeticOverflow = 7
    | ConflictingFx = 8

[<Struct>]
type MarkFailure = { Key: string; Issue: MarkIssue }

[<Struct>]
type PositionValue =
    { Key: string
      MarketValue: decimal
      PriceGain: decimal
      CurrencyGain: decimal
      AccruedInterest: decimal }
    member this.UnrealizedGain = this.PriceGain + this.CurrencyGain

/// A rejected portfolio has no total. Individual errors refer to the supplied position keys.
type PortfolioValue =
    { BaseCurrency: string
      Positions: PositionValue array
      Failures: MarkFailure array
      NetAssetValue: Nullable<decimal> }

[<Struct>]
type MarkChange =
    { UnrealizedGain: decimal
      CarryingAdjustment: decimal }

[<RequireQualifiedAccess>]
module PortfolioValuation =
    /// Caller supplies signed, policy-rounded amounts. Repeated marks post only the change.
    let Changes (marketValue: decimal, costBasis: decimal, priorCarryingValue: decimal) =
        { UnrealizedGain = marketValue - costBasis
          CarryingAdjustment = marketValue - priorCarryingValue }

    let Translate (amount: decimal, rate: decimal) =
        if rate <= 0m then invalidArg (nameof rate) "FX rate must be positive."
        amount * rate

    let NetAssets (assets: decimal, liabilities: decimal) = assets - liabilities

    let PerUnit (nav: decimal, outstanding: decimal, inception: decimal, precision: int) =
        let price = if outstanding <= 0m then inception else nav / outstanding
        Decimal.Round(price, precision, MidpointRounding.ToEven)

    let private price (position: PositionMark) fx =
        let units = position.Quantity * position.Multiplier * 1m<Unit>
        let mark = position.ApprovedPrice.Value * 1m<Local/Unit>
        let conversion = fx * 1m<Functional/Local>
        let market = units * mark * conversion
        let basis = position.FunctionalBasis * 1m<Functional>
        let fxGain = position.LocalBasis * 1m<Local> * conversion - basis
        // Assign the decimal translation residual to price gain so the two legs reconcile.
        let priceGain = market - basis - fxGain
        { Key = position.Key
          MarketValue = decimal market
          PriceGain = decimal priceGain
          CurrencyGain = decimal fxGain
          AccruedInterest = decimal (position.LocalAccruedInterest * 1m<Local> * conversion) }

    let private normalize (currency: string) =
        if isNull currency then "" else currency.Trim().ToUpperInvariant()

    let private validCurrency (currency: string) =
        currency.Length = 3 && Seq.forall Char.IsAsciiLetterUpper currency

    /// Cash, non-fee liabilities and unpaid fees are functional-currency balances.
    /// The caller supplies the complete expected population, including unavailable observations.
    let Evaluate (baseCurrency: string, cash: decimal, liabilities: decimal, accruedFees: decimal, positions: PositionMark array) =
        ArgumentException.ThrowIfNullOrWhiteSpace baseCurrency
        ArgumentNullException.ThrowIfNull positions
        if liabilities < 0m || accruedFees < 0m then invalidArg (nameof liabilities) "Use positive liability and fee magnitudes."
        let currency = normalize baseCurrency
        if not (validCurrency currency) then invalidArg (nameof baseCurrency) "Expected a three-letter currency code."
        let seen = HashSet<string>(StringComparer.Ordinal)
        let rates = Dictionary<string, decimal>(StringComparer.Ordinal)
        let failures = ResizeArray<MarkFailure>()
        let values = ResizeArray<PositionValue>(positions.Length)
        let mutable assets = cash
        for item in positions do
            let reject issue = failures.Add { Key = item.Key; Issue = issue }
            let local = normalize item.Currency
            let domestic = currency = local
            let fx = item.FxRateToBase.GetValueOrDefault(1m)
            if String.IsNullOrWhiteSpace item.Key || not (validCurrency local)
               || item.Quantity = 0m || item.Multiplier <= 0m then reject MarkIssue.InvalidPosition
            elif not (seen.Add(item.Key.Trim())) then reject MarkIssue.DuplicateKey
            elif not item.ApprovedPrice.HasValue then reject MarkIssue.MissingPrice
            elif item.ApprovedPrice.Value < 0m then reject MarkIssue.InvalidPrice
            elif not domestic && not item.FxRateToBase.HasValue then reject MarkIssue.MissingFx
            elif fx <= 0m || (domestic && fx <> 1m) then reject MarkIssue.InvalidFx
            elif (domestic && item.LocalBasis <> item.FunctionalBasis)
                 || (item.LocalBasis <> 0m && sign item.LocalBasis <> sign item.Quantity)
                 || (item.FunctionalBasis <> 0m && sign item.FunctionalBasis <> sign item.Quantity) then
                reject MarkIssue.InconsistentBasis
            elif not domestic && not (rates.TryAdd(local, fx)) && rates[local] <> fx then
                reject MarkIssue.ConflictingFx
            else
                try
                    let value = price item fx
                    assets <- assets + value.MarketValue + value.AccruedInterest
                    values.Add value
                with :? OverflowException -> reject MarkIssue.ArithmeticOverflow

        let total =
            if failures.Count > 0 then Nullable()
            else
                try Nullable(NetAssets(assets, liabilities + accruedFees))
                with :? OverflowException ->
                    failures.Add { Key = currency; Issue = MarkIssue.ArithmeticOverflow }
                    Nullable()
        { BaseCurrency = currency; Positions = values.ToArray()
          Failures = failures.ToArray(); NetAssetValue = total }
