namespace Meridian.FSharp.Trading

open System
open System.Collections.Generic

/// Indices refer to the first worst percentage decline and the first later observation
/// at its preceding peak. A missing trough or recovery has index -1.
[<Struct>]
type Drawdown =
    { Amount: decimal
      Fraction: decimal
      TroughIndex: int
      RecoveryIndex: int }
    member this.CalmarRatio (annualizedReturn: decimal) =
        if this.Fraction = 0m then 0.0 else float annualizedReturn / float this.Fraction

[<RequireQualifiedAccess>]
module PerformanceStatistics =
    /// Measure monetary and proportional losses independently. A later, deeper
    /// percentage decline starts a new recovery window, even after an earlier recovery.
    let MaxDrawdown (initial: decimal, equity: seq<decimal>) =
        let mutable peak = initial
        let mutable amount = 0m
        let mutable fraction = 0m
        let mutable trough = -1
        let mutable recovery = -1
        let mutable index = 0
        for value in equity do
            if value >= peak then
                if trough >= 0 && recovery < 0 then recovery <- index
                peak <- value
            else
                let decline = peak - value
                amount <- max amount decline
                let loss = if peak > 0m then decline / peak else 0m
                if loss > fraction then
                    fraction <- loss
                    trough <- index
                    recovery <- -1
            index <- index + 1
        { Amount = amount; Fraction = fraction; TroughIndex = trough; RecoveryIndex = recovery }

    /// Share one date-aligned excess-return series. Sharpe uses sample volatility,
    /// Sortino uses RMS over negative excess returns only. Both use calendar years.
    let RiskAdjustedReturns (periods: IReadOnlyList<struct (DateOnly * float)>, annualRate: float,
                             rates: IReadOnlyDictionary<DateOnly, float>) =
        if periods.Count < 2 then struct (0.0, 0.0)
        else
            let excess = Array.zeroCreate<float> periods.Count
            let mutable total = 0.0
            let mutable downsideSquares = 0.0
            let mutable downsideCount = 0
            for i = 0 to periods.Count - 1 do
                let struct (date, dailyReturn) = periods[i]
                let mutable rate = 0.0
                if isNull rates || not (rates.TryGetValue(date, &rate)) then rate <- annualRate
                let value = dailyReturn - rate / 365.0
                excess[i] <- value
                total <- total + value
                if value < 0.0 then
                    downsideSquares <- downsideSquares + value * value
                    downsideCount <- downsideCount + 1

            let mean = total / float periods.Count
            let mutable squares = 0.0
            for value in excess do
                let delta = value - mean
                squares <- squares + delta * delta
            let annualize deviation =
                if deviation < 1e-10 then 0.0 else mean / deviation * sqrt 365.0
            let sharpe = annualize (sqrt (squares / float (periods.Count - 1)))
            let sortino =
                if downsideCount = 0 then Double.PositiveInfinity
                else annualize (sqrt (downsideSquares / float downsideCount))
            struct (sharpe, sortino)
