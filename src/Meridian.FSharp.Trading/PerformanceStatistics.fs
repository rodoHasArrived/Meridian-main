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

/// Incremental drawdown. Preserve the earliest trough of a tied maximum and
/// the first subsequent recovery, independently of the largest monetary loss.
[<Struct>]
type DrawdownAccumulator =
    val mutable private peak: decimal
    val mutable private amount: decimal
    val mutable private fraction: decimal
    val mutable private count: int
    val mutable private trough: int
    val mutable private recovery: int

    new(initial: decimal) =
        { peak = initial; amount = 0m; fraction = 0m; count = 0; trough = 0; recovery = 0 }

    member this.Add(value: decimal) =
        this.count <- this.count + 1
        if value >= this.peak then
            if this.trough > 0 && this.recovery = 0 then this.recovery <- this.count
            this.peak <- value
        else
            let decline = this.peak - value
            this.amount <- max this.amount decline
            let loss = if this.peak > 0m then decline / this.peak else 0m
            if loss > this.fraction then
                this.fraction <- loss
                this.trough <- this.count
                this.recovery <- 0

    member this.Current =
        { Amount = this.amount; Fraction = this.fraction
          TroughIndex = this.trough - 1; RecoveryIndex = this.recovery - 1 }

/// Single-pass Welford moments for already adjusted observations.
[<Struct>]
type ReturnMoments =
    val mutable private count: int
    val mutable private mean: double
    val mutable private squares: double
    val mutable private losses: int
    val mutable private downsideSquares: double
    val mutable private gains: double
    val mutable private shortfall: double

    member this.Add(value: double) =
        if not (Double.IsFinite value) then invalidArg (nameof value) "Expected a finite observation."
        this.count <- Checked.(+) this.count 1
        let difference = value - this.mean
        this.mean <- this.mean + difference / float this.count
        this.squares <- this.squares + difference * (value - this.mean)
        if value < 0.0 then
            this.downsideSquares <- this.downsideSquares + value * value
            this.losses <- this.losses + 1
            this.shortfall <- this.shortfall - value
        else this.gains <- this.gains + value

    member this.Count = this.count
    member this.Mean = this.mean
    member this.SampleDeviation =
        if this.count < 2 then 0.0 else sqrt (this.squares / float (this.count - 1))
    member this.DownsideDeviation =
        if this.losses = 0 then 0.0 else sqrt (this.downsideSquares / float this.losses)
    member this.Omega =
        if this.shortfall > 0.0 then Nullable(this.gains / this.shortfall) else Nullable()

    /// Compatibility convention. Persisted live metrics require finite numbers,
    /// while the historical engine represents no downside by positive infinity.
    member this.AnnualizedRatios(periodsPerYear: int, finiteOnly: bool) =
        if periodsPerYear < 1 then invalidArg (nameof periodsPerYear) "Expected a positive frequency."
        if this.count < 2 then struct (0.0, 0.0)
        else
            let root = sqrt (float periodsPerYear)
            let inline ratio mean scale deviation =
                if deviation < 1e-10 then 0.0 else mean / deviation * scale
            let sortino =
                if this.losses = 0 && not finiteOnly then Double.PositiveInfinity
                else ratio this.mean root this.DownsideDeviation
            struct (ratio this.mean root this.SampleDeviation, sortino)

[<RequireQualifiedAccess>]
module PerformanceStatistics =
    let MaxDrawdown (initial: decimal, equity: seq<decimal>) =
        let mutable state = DrawdownAccumulator(initial)
        for value in equity do state.Add value
        state.Current

    /// Largest magnitude reported for a compounded return figure. Annualising a short run can
    /// exceed the decimal range or reach infinity; such figures are reported, not traded on.
    [<Literal>]
    let MaxReportedReturn = 1e12

    /// Compound annual growth of a total return earned over `years`, for backtest and live runs
    /// alike. Each caller measures `years` for its own run (snapshot dates, or session time) and
    /// floors it above zero. A loss of 100% or more has no real root and is reported as -100%.
    let AnnualizedReturn (totalReturn: decimal, years: float) : decimal =
        if totalReturn <= -1m then -1m
        else
            let annualized = Math.Pow(1.0 + float totalReturn, 1.0 / years) - 1.0
            if Double.IsNaN annualized then 0m
            else decimal (Math.Clamp(annualized, -MaxReportedReturn, MaxReportedReturn))

    /// Share one date-aligned excess-return series. Sharpe uses sample volatility,
    /// Sortino uses RMS over negative excess returns only. Both use calendar years.
    let RiskAdjustedReturns (periods: IReadOnlyList<struct (DateOnly * float)>, annualRate: float,
                             rates: IReadOnlyDictionary<DateOnly, float>) =
        if periods.Count < 2 then struct (0.0, 0.0)
        else
            let mutable moments = ReturnMoments()
            for i = 0 to periods.Count - 1 do
                let struct (date, dailyReturn) = periods[i]
                let mutable rate = 0.0
                if isNull rates || not (rates.TryGetValue(date, &rate)) then rate <- annualRate
                moments.Add(dailyReturn - rate / 365.0)
            moments.AnnualizedRatios(365, false)
