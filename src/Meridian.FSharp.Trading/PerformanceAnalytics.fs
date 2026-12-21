namespace Meridian.FSharp.Trading

open System

/// Parallel variance formulas (Chan, Golub and LeVeque). The zero-initialized struct is empty.
[<Struct>]
type private Pair =
    { N: int
      X: double
      Y: double
      XX: double
      YY: double
      XY: double
      Growth: double
      BenchmarkGrowth: double }

    static member Point(x, y) =
        if not (Double.IsFinite x && Double.IsFinite y) || x < -1.0 || y < -1.0 then
            invalidArg (nameof x) "Expected finite simple returns no smaller than -100%."
        { N = 1; X = x; Y = y; XX = 0.0; YY = 0.0; XY = 0.0; Growth = 1.0 + x; BenchmarkGrowth = 1.0 + y }

    static member Join(left: Pair, right: Pair) =
        if left.N = 0 then right
        elif right.N = 0 then left
        else
            let n = Checked.(+) left.N right.N
            let weight = float right.N / float n
            let scale = float left.N * weight
            let dx = right.X - left.X
            let dy = right.Y - left.Y
            let result =
                { N = n
                  X = left.X + weight * dx
                  Y = left.Y + weight * dy
                  XX = left.XX + right.XX + scale * dx * dx
                  YY = left.YY + right.YY + scale * dy * dy
                  XY = left.XY + right.XY + scale * dx * dy
                  Growth = left.Growth * right.Growth
                  BenchmarkGrowth = left.BenchmarkGrowth * right.BenchmarkGrowth }
            if not (Double.IsFinite result.Growth && Double.IsFinite result.BenchmarkGrowth
                    && Double.IsFinite result.XX && Double.IsFinite result.YY && Double.IsFinite result.XY) then
                raise (ArithmeticException("Compounded series or variance exceeds numerical range."))
            result

    member p.Correlation =
        if p.XX > 0.0 && p.YY > 0.0 then Nullable(Math.Clamp(p.XY / sqrt p.XX / sqrt p.YY, -1.0, 1.0))
        else Nullable()

/// Simple returns and drawdowns in fractions, periods in observations.
/// Unidentified ratios and an unrecovered trough are absent.
[<Struct>]
type PerformanceSummary =
    { Count: int
      ArithmeticMean: double
      GeometricMean: double
      CumulativeReturn: double
      Cagr: Nullable<double>
      AnnualVolatility: Nullable<double>
      Sharpe: Nullable<double>
      Sortino: Nullable<double>
      DownsideDeviation: double
      Omega: Nullable<double>
      MaxDrawdown: double
      LongestUnderwaterPeriods: int
      RecoveryPeriods: Nullable<int>
      UlcerIndex: double
      Calmar: Nullable<double>
      BenchmarkReturn: double
      ActiveReturn: double
      AnnualTrackingError: Nullable<double>
      InformationRatio: Nullable<double>
      Beta: Nullable<double>
      AnnualAlpha: Nullable<double>
      Correlation: Nullable<double> }

/// One aligned asset/benchmark pair per period. A constant annual hurdle is prorated
/// arithmetically. Tracking error uses a separate stable series of active returns.
[<Sealed>]
type PerformanceSeries(periodsPerYear: int, annualHurdle: double) =
    do
        if periodsPerYear < 1 then invalidArg (nameof periodsPerYear) "Expected a positive frequency."
        if not (Double.IsFinite annualHurdle) then invalidArg (nameof annualHurdle) "Expected a finite rate."
    let frequency = float periodsPerYear
    let hurdle = annualHurdle / frequency
    let mutable pair = Unchecked.defaultof<Pair>
    let mutable excess = ReturnMoments()
    let mutable active = ReturnMoments()
    let mutable peak, worst, squares = 1.0, 0.0, 0.0
    let mutable returnScale = 0.0
    let mutable duration, longest, trough = 0, 0, 0
    let mutable recovery = Nullable<int>()

    member _.Add(assetReturn: double, benchmarkReturn: double) =
        let next = Pair.Join(pair, Pair.Point(assetReturn, benchmarkReturn))
        // An invalid excess return must not advance the paired stream.
        excess.Add(assetReturn - hurdle)
        active.Add(assetReturn - benchmarkReturn)
        pair <- next
        returnScale <- max returnScale (max (abs assetReturn) (abs benchmarkReturn))
        // A round trip such as 0.95 * (1 + 5/95) can finish an ulp below the peak.
        if pair.Growth >= peak - 8.0 * (peak - Double.BitDecrement peak) then
            if trough > 0 && not recovery.HasValue then recovery <- Nullable(pair.N - trough)
            peak <- max peak pair.Growth
            duration <- 0
        else
            duration <- duration + 1
            longest <- max duration longest
            let drawdown = 1.0 - pair.Growth / peak
            squares <- squares + drawdown * drawdown
            if drawdown > worst then
                worst <- drawdown
                trough <- pair.N
                recovery <- Nullable()

    member _.Snapshot() =
        if pair.N = 0 then invalidOp "At least one aligned observation is required."
        let n = float pair.N
        let root = sqrt frequency
        let optional value = if Double.IsFinite value then Nullable value else Nullable()
        let ratio x y = if y > 0.0 then optional (x / y) else Nullable()
        let annual deviation = if pair.N >= 2 then optional (deviation * root) else Nullable()
        let cagr = Math.Pow(pair.Growth, frequency / n) - 1.0
        let noise = 8.0 * (returnScale - Double.BitDecrement returnScale)
        let tracking = if active.SampleDeviation <= noise then 0.0 else active.SampleDeviation
        let beta = ratio pair.XY pair.YY
        let alpha =
            if beta.HasValue then optional (frequency * (excess.Mean - beta.Value * (pair.Y - hurdle)))
            else Nullable()
        { Count = pair.N
          ArithmeticMean = pair.X
          GeometricMean = Math.Pow(pair.Growth, 1.0 / n) - 1.0
          CumulativeReturn = pair.Growth - 1.0
          Cagr = optional cagr
          AnnualVolatility = annual excess.SampleDeviation
          Sharpe = ratio (root * excess.Mean) excess.SampleDeviation
          Sortino = ratio (root * excess.Mean) excess.DownsideDeviation
          DownsideDeviation = excess.DownsideDeviation
          Omega = excess.Omega
          MaxDrawdown = worst
          LongestUnderwaterPeriods = longest
          RecoveryPeriods = recovery
          UlcerIndex = sqrt (squares / n)
          Calmar = ratio cagr worst
          BenchmarkReturn = pair.BenchmarkGrowth - 1.0
          ActiveReturn = pair.Growth - pair.BenchmarkGrowth
          AnnualTrackingError = annual tracking
          InformationRatio = ratio (root * active.Mean) tracking
          Beta = beta
          AnnualAlpha = alpha
          Correlation = pair.Correlation }

[<Struct>]
type RollingSummary =
    { CumulativeReturn: double
      BenchmarkReturn: double
      Correlation: Nullable<double> }

/// O(window) storage, amortized constant time per observation. Each completed block
/// becomes a table of suffixes, so expiration never subtracts nearly equal variances
/// or divides by a zero growth factor after a total loss.
[<Sealed>]
type RollingPerformance(window: int) =
    do if window < 1 then invalidArg (nameof window) "Expected a positive window."
    let block = Array.zeroCreate<Pair> window
    let mutable filled = false
    let mutable index = 0
    let mutable prefix = Unchecked.defaultof<Pair>

    member _.Add(assetReturn: double, benchmarkReturn: double) =
        let point = Pair.Point(assetReturn, benchmarkReturn)
        let next = Pair.Join(prefix, point)
        let full = index + 1 = window
        let current = if filled && not full then Pair.Join(next, block[index+1]) else next
        block[index] <- point
        let ready = full || filled
        if full then
            for j = window - 2 downto 0 do block[j] <- Pair.Join(block[j], block[j+1])
            prefix <- Unchecked.defaultof<Pair>
            index <- 0
            filled <- true
        else
            prefix <- next
            index <- index + 1
        if ready then
            Nullable { CumulativeReturn = current.Growth - 1.0
                       BenchmarkReturn = current.BenchmarkGrowth - 1.0
                       Correlation = current.Correlation }
        else Nullable()
