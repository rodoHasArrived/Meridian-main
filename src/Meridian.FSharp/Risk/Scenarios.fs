namespace Meridian.FSharp.Risk

open System
open System.Collections.Generic
open Meridian.FSharp.Pricing

/// Each price and scheduled payment is expressed per pricing unit in the holding's currency.
[<RequireQualifiedAccess>]
type RiskInstrument =
    | Equity of Price: decimal
    | Vanilla of Underlying: string * Terms: OptionSpec * AmericanSteps: int
    | Bond of Terms: BondTerms

[<Struct>]
type LiquidityAssumption =
    { DailyUnits: decimal
      Participation: decimal
      FullSpreadFraction: decimal }

/// One consolidated signed holding per instrument. Loadings are dimensionless
/// sensitivities of the equity/underlying or bond price to supplied factor returns.
type ScenarioHolding =
    { Key: string
      Issuer: string
      Sector: string
      AssetClass: string
      Currency: string
      FxToBase: decimal
      Quantity: decimal
      Multiplier: decimal
      Instrument: RiskInstrument
      Liquidity: LiquidityAssumption
      FactorLoadings: IReadOnlyDictionary<string, decimal> }

/// Relative equity and FX returns, additive volatility (0.15 is fifteen points),
/// rate/spread changes in basis points and multiples of observed spread and depth.
type MarketShock =
    { EquityReturn: decimal
      RateBps: decimal
      CreditSpreadBps: decimal
      VolatilityChange: double
      SpreadMultiple: decimal
      DepthMultiple: decimal
      CurrencyReturns: IReadOnlyDictionary<string, decimal> }

[<Struct>]
type Exposure =
    { Name: string
      Net: decimal
      Gross: decimal
      GrossWeight: Nullable<decimal> }

[<Struct>]
type OptionExposure =
    { Underlying: string
      Currency: string
      Delta: decimal
      Gamma: decimal
      Theta: decimal
      Vega: decimal
      Rho: decimal }

type ScenarioLine =
    { Key: string
      Baseline: decimal
      Stressed: decimal
      MarketPnl: decimal
      CurrencyPnl: decimal
      UnderlyingExposure: decimal
      BondDv01: decimal
      OptionGreeks: Nullable<OptionExposure>
      LiquidationDays: Nullable<decimal>
      LiquidationCost: Nullable<decimal> }

type ScenarioResult =
    { BaseCurrency: string
      Positions: ScenarioLine array
      Net: decimal
      Gross: decimal
      StressedNet: decimal
      StressedGross: decimal
      StressedEquity: decimal
      Drawdown: DrawdownCheck
      ByIssuer: Exposure array
      BySector: Exposure array
      ByAssetClass: Exposure array
      ByCurrency: Exposure array
      Factors: IReadOnlyDictionary<string, decimal>
      Greeks: OptionExposure array
      BondDv01: decimal
      LiquidationDays: Nullable<decimal>
      LiquidationCost: Nullable<decimal> }
    member this.Pnl = this.StressedNet - this.Net

[<RequireQualifiedAccess>]
module internal OptionMove =
    /// Option terms after a relative spot move, additive volatility and rate changes, and elapsed time.
    let apply (terms: OptionSpec) (spotReturn: decimal) volatilityChange (rateBps: decimal) yearsLater =
        { terms with
            Spot = terms.Spot * double (1m + spotReturn)
            Volatility = terms.Volatility + volatilityChange
            Rate = terms.Rate + double (FixedIncome.RateChange rateBps)
            Years = max 0.0 (terms.Years - yearsLater) }

[<RequireQualifiedAccess>]
module Scenarios =
    let private label (value: string) =
        ArgumentException.ThrowIfNullOrWhiteSpace value
        value.Trim().ToUpperInvariant()

    let private currency value =
        let code = label value
        if code.Length <> 3 || not (Seq.forall Char.IsAsciiLetterUpper code) then
            invalidArg (nameof value) "Expected a three-letter currency code."
        code

    let private market (holding: ScenarioHolding) (shock: MarketShock) =
        let units = holding.Quantity * holding.Multiplier
        let fx = holding.FxToBase
        match holding.Instrument with
        | RiskInstrument.Equity spot ->
            if spot <= 0m then invalidArg (nameof holding) "An equity mark must be positive."
            let initial = units * spot
            struct (initial, initial * (1m + shock.EquityReturn), initial * fx, 0m, Nullable())
        | RiskInstrument.Bond terms ->
            let prices = FixedIncome.Revalue(terms, shock.RateBps, shock.CreditSpreadBps)
            let initial = units * prices.Baseline.DirtyPrice
            struct (initial, units * prices.Stressed.DirtyPrice, initial * fx, units * prices.Baseline.Dv01 * fx, Nullable())
        | RiskInstrument.Vanilla (underlying, terms, steps) ->
            // Convert each per-unit quote once and scale in decimal. Equal and opposite
            // economic holdings then cancel exactly across different contract counts.
            let quote inputs =
                if steps = 0 then BlackScholes.european inputs else BinomialTree.american inputs steps
            let normal = quote terms
            let changed = quote (OptionMove.apply terms shock.EquityReturn shock.VolatilityChange shock.RateBps 0.0)
            let greeks =
                { Underlying = label underlying; Currency = currency holding.Currency
                  Delta = units * decimal normal.Delta; Gamma = units * decimal normal.Gamma
                  Theta = units * decimal normal.Theta * fx; Vega = units * decimal normal.Vega * fx; Rho = units * decimal normal.Rho * fx }
            struct (units * decimal normal.Price, units * decimal changed.Price, greeks.Delta * decimal terms.Spot * fx, 0m, Nullable greeks)

    let private revalue (moves: Dictionary<string, decimal>) (shock: MarketShock) (holding: ScenarioHolding) =
        let local = currency holding.Currency
        let fx = holding.FxToBase
        let afterFx = fx * (1m + moves.GetValueOrDefault local)
        if afterFx <= 0m then invalidArg (nameof holding) "Stressed FX must remain positive."
        let struct (initial, changed, exposure, dv01, greeks) = market holding shock
        let baseline = initial * fx
        let stressed = changed * afterFx
        let marketPnl = changed * fx - baseline
        let liquidity = holding.Liquidity
        if liquidity.DailyUnits < 0m || liquidity.Participation <= 0m || liquidity.Participation > 1m
           || liquidity.FullSpreadFraction < 0m then invalidArg (nameof holding) "Invalid participation, volume or spread."
        let capacity = liquidity.DailyUnits * liquidity.Participation * shock.DepthMultiple
        let halfSpread = liquidity.FullSpreadFraction * shock.SpreadMultiple / 2m
        let liquid = capacity > 0m && halfSpread < 1m
        { Key = holding.Key; Baseline = baseline; Stressed = stressed
          MarketPnl = marketPnl; CurrencyPnl = stressed - baseline - marketPnl
          UnderlyingExposure = exposure; BondDv01 = dv01; OptionGreeks = greeks
          LiquidationDays = if liquid then Nullable(abs holding.Quantity / capacity) else Nullable()
          LiquidationCost = if liquid then Nullable(abs stressed * halfSpread) else Nullable() }

    let private byGroup gross (rows: (ScenarioHolding * ScenarioLine) array) group =
        rows
        |> Array.groupBy (fun (holding, _) -> label (group holding))
        |> Array.map (fun (key, items) ->
            let total = items |> Array.sumBy (fun (_, line) -> abs line.Baseline)
            { Name = key; Net = items |> Array.sumBy (fun (_, line) -> line.Baseline)
              Gross = total; GrossWeight = if gross > 0m then Nullable(total / gross) else Nullable() })
        |> Array.sortBy _.Name

    let private aggregateGreeks (lines: ScenarioLine array) =
        lines
        |> Array.choose (fun line -> Option.ofNullable line.OptionGreeks)
        |> Array.groupBy (fun x -> x.Underlying, x.Currency)
        |> Array.map (fun ((symbol, local), items) ->
            { Underlying = symbol; Currency = local
              Delta = items |> Array.sumBy _.Delta; Gamma = items |> Array.sumBy _.Gamma
              Theta = items |> Array.sumBy _.Theta; Vega = items |> Array.sumBy _.Vega
              Rho = items |> Array.sumBy _.Rho })
        |> Array.sortBy (fun x -> x.Underlying, x.Currency)

    /// All-or-nothing hypothetical revaluation. Equity includes cash and liabilities
    /// supplied by the caller. Unchanged balances stay in equity. No trading authority.
    let Evaluate (baseCurrency: string, equity: decimal, peak: decimal, drawdownLimit: decimal,
                  holdings: ScenarioHolding array, shock: MarketShock) =
        ArgumentNullException.ThrowIfNull holdings
        ArgumentNullException.ThrowIfNull shock
        ArgumentNullException.ThrowIfNull shock.CurrencyReturns
        if shock.EquityReturn <= -1m || shock.DepthMultiple < 0m || shock.SpreadMultiple < 0m
           || not (Double.IsFinite shock.VolatilityChange) then invalidArg (nameof shock) "Invalid market shock."
        let reporting = currency baseCurrency
        let moves = Dictionary<string, decimal>(StringComparer.Ordinal)
        for KeyValue(key, move) in shock.CurrencyReturns do
            let code = currency key
            if move <= -1m || (code = reporting && move <> 0m) || not (moves.TryAdd(code, move)) then
                invalidArg (nameof shock) "Expected unique FX shocks and an unchanged base currency."
        let rates = Dictionary<string, decimal>(StringComparer.Ordinal)
        rates.Add(reporting, 1m)
        let spots = Dictionary<struct (string * string), double>()
        let keys = HashSet<string>(StringComparer.Ordinal)
        let factors = SortedDictionary<string, decimal>(StringComparer.Ordinal)
        let rows =
            holdings
            |> Array.map (fun h ->
                ArgumentNullException.ThrowIfNull h
                ArgumentNullException.ThrowIfNull h.Instrument
                ArgumentNullException.ThrowIfNull h.FactorLoadings
                let code = currency h.Currency
                if not (keys.Add(label h.Key)) || h.Quantity = 0m || h.Multiplier <= 0m then
                    invalidArg (nameof holdings) "Expected a unique nonempty holding and a positive multiplier."
                if h.FxToBase <= 0m || (not (rates.TryAdd(code, h.FxToBase)) && rates[code] <> h.FxToBase) then
                    invalidArg (nameof holdings) "FX rates must be positive, consistent and one for the base currency."
                match h.Instrument with
                | RiskInstrument.Vanilla(symbol, terms, _) ->
                    let key = struct (label symbol, code)
                    if not (spots.TryAdd(key, terms.Spot)) && spots[key] <> terms.Spot then
                        invalidArg (nameof holdings) "Options on the same underlying and currency require one spot observation."
                | _ -> ()
                let line = revalue moves shock h
                let names = HashSet<string>(StringComparer.Ordinal)
                for KeyValue(name, loading) in h.FactorLoadings do
                    let factor = label name
                    if not (names.Add factor) then invalidArg (nameof holdings) "Duplicate factor name."
                    factors[factor] <- factors.GetValueOrDefault factor + line.UnderlyingExposure * loading
                h, line)
        let lines = Array.map snd rows
        let net = lines |> Array.sumBy _.Baseline
        let gross = lines |> Array.sumBy (fun x -> abs x.Baseline)
        let stressed = lines |> Array.sumBy _.Stressed
        let after = equity + (stressed - net)
        let complete = lines |> Array.forall _.LiquidationDays.HasValue
        let days = if lines.Length = 0 then 0m else lines |> Array.map _.LiquidationDays.GetValueOrDefault() |> Array.max
        { BaseCurrency = reporting; Positions = lines; Net = net; Gross = gross; StressedNet = stressed
          StressedGross = lines |> Array.sumBy (fun x -> abs x.Stressed)
          StressedEquity = after; Drawdown = PortfolioRisk.Drawdown(peak, after, drawdownLimit)
          ByIssuer = byGroup gross rows _.Issuer; BySector = byGroup gross rows _.Sector
          ByAssetClass = byGroup gross rows _.AssetClass; ByCurrency = byGroup gross rows _.Currency
          Factors = factors; Greeks = aggregateGreeks lines; BondDv01 = lines |> Array.sumBy _.BondDv01
          LiquidationDays = if complete then Nullable days else Nullable()
          LiquidationCost = if complete then Nullable(lines |> Array.sumBy _.LiquidationCost.Value) else Nullable() }
