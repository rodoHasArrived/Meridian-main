namespace Meridian.FSharp.Risk

open System
open System.Collections.Generic

[<Struct>]
type HistoricalLoss =
    { Observations: int
      Confidence: decimal
      LowerReturnQuantile: double
      ValueAtRisk: double
      ExpectedShortfall: double }

/// Expected shortfall split across the input columns. TailWeights follow the input rows and sum
/// to one: each is the share of the tail mean that row carries. A hedge can contribute negatively.
type TailAttribution =
    { Loss: HistoricalLoss
      TailWeights: double array
      Contributions: double array }

/// Entries follow the input column order. Correlation is unavailable for a
/// constant series. Euler contributions are undefined for a riskless portfolio.
type DiversificationReport =
    { Observations: int
      AnnualCovariance: double[,]
      Correlation: Nullable<double>[,]
      AnnualVolatility: double
      VolatilityContributions: Nullable<double> array }

[<Struct>]
type LinearStress =
    { Stressed: decimal
      Change: decimal
      Maintenance: Nullable<decimal>
      StressedMaintenance: Nullable<decimal> }

[<Struct>]
type ReverseStress =
    { Status: string
      Change: Nullable<decimal> }

[<Struct>]
type DrawdownCheck =
    { Fraction: decimal
      Limit: decimal
      Breached: bool }

/// Advisory calculations only. No order authorization, broker maintenance or position mutation.
[<RequireQualifiedAccess>]
module PortfolioRisk =
    /// R1 lower-tail quantile of aligned returns. Positive risk numbers denote losses.
    /// ES integrates exactly the selected tail mass, weighting a boundary observation
    /// fractionally instead of swallowing every tie at the cutoff.
    let Historical (returns: IReadOnlyList<double>, confidence: decimal) =
        ArgumentNullException.ThrowIfNull returns
        if confidence <= 0m || confidence >= 1m then invalidArg (nameof confidence) "Expected confidence in (0, 1)."
        let mass = decimal returns.Count * (1m - confidence)
        if mass < 1m then invalidArg (nameof returns) "The history must cover at least one tail observation."
        let sorted = Array.zeroCreate returns.Count
        for i = 0 to sorted.Length - 1 do
            let value = returns[i]
            if not (Double.IsFinite value) then invalidArg (nameof returns) "Returns must be finite and aligned."
            sorted[i] <- value
        Array.Sort sorted
        let cutoff = sorted[int (Decimal.Ceiling mass) - 1]
        let whole = int mass
        let mutable es = 0.0
        for i = 0 to whole - 1 do es <- es - sorted[i] / double mass
        es <- es - cutoff * (double (mass - decimal whole) / double mass)
        if not (Double.IsFinite es) then raise (ArithmeticException("Tail mean outside numerical range."))
        { Observations = sorted.Length; Confidence = confidence; LowerReturnQuantile = cutoff
          ValueAtRisk = -cutoff; ExpectedShortfall = es }

    // Neumaier compensation leaves a second-order sum error. Allow first-order
    // rounding for decimal conversion and multiplication, plus gamma(n)^2 for
    // the accumulated corrections. Scale by absolute exposure, never a fixed return.
    let private cancellationLimit terms =
        let u = 1.0 - Double.BitDecrement 1.0
        let nu = double terms * u
        let gamma = nu / (1.0 - nu)
        8.0 * u + gamma * gamma

    /// Return rows are synchronous periods and columns follow signed, fixed portfolio weights.
    /// The unallocated weight is non-interest-bearing cash. No missing row or weight is imputed.
    let private weightedReturns (weights: decimal array) (returns: double[,]) =
        ArgumentNullException.ThrowIfNull weights
        ArgumentNullException.ThrowIfNull returns
        if weights.Length = 0 || returns.GetLength(1) <> weights.Length then
            invalidArg (nameof returns) "One return column per weight is required."
        let exposure = Array.map double weights
        let threshold = cancellationLimit weights.Length
        Array.init (returns.GetLength(0)) (fun i ->
            let mutable total, correction, gross = 0.0, 0.0, 0.0
            for j = 0 to exposure.Length - 1 do
                let term = exposure[j] * returns[i,j]
                let next = total + term
                let error =
                    if abs total >= abs term then (total - next) + term
                    else (term - next) + total
                correction <- correction + error
                gross <- gross + abs term
                total <- next
            let net = total + correction
            if not (Double.IsFinite net && Double.IsFinite gross) then
                invalidArg (nameof returns) "Expected finite aligned observations."
            if abs net <= threshold * gross then 0.0 else net)

    let WeightedHistory (weights: decimal array, returns: double[,], confidence: decimal) =
        Historical(weightedReturns weights returns, confidence)

    /// Expected shortfall of the weighted history and each column's part of it: the tail-weighted
    /// mean of -w_j * r_tj over the same tail Historical averages. Rows tied at the cutoff share its
    /// remaining mass equally, so the split does not depend on row order.
    let TailContributions (weights: decimal array, returns: double[,], confidence: decimal) =
        let combined = weightedReturns weights returns
        let loss = Historical(combined, confidence)
        let mass = double (decimal combined.Length * (1m - confidence))
        let mutable below, tied = 0, 0
        for value in combined do
            if value < loss.LowerReturnQuantile then below <- below + 1
            elif value = loss.LowerReturnQuantile then tied <- tied + 1
        let boundary = (mass - double below) / double tied / mass
        let tail =
            combined |> Array.map (fun value ->
                if value < loss.LowerReturnQuantile then 1.0 / mass
                elif value = loss.LowerReturnQuantile then boundary
                else 0.0)
        let contributions =
            Array.init weights.Length (fun j ->
                let exposure = double weights[j]
                let mutable total = 0.0
                for t = 0 to tail.Length - 1 do
                    if tail[t] > 0.0 then total <- total - tail[t] * exposure * returns[t,j]
                total)
        { Loss = loss; TailWeights = tail; Contributions = contributions }

    /// Sample covariance and Euler contributions w_i * Cov(r_i, p) / volatility(p).
    /// Center the combined series directly so near-offsetting positions do not
    /// subtract large, nearly equal variances to obtain portfolio volatility.
    let Diversification (weights: decimal array, returns: double[,], periodsPerYear: int) =
        if periodsPerYear < 1 then invalidArg (nameof periodsPerYear) "Expected a positive frequency."
        let combined = weightedReturns weights returns
        let n, m = combined.Length, weights.Length
        if n < 2 then invalidArg (nameof returns) "Sample covariance requires at least two periods."
        let means = Array.zeroCreate m
        let mutable average = 0.0
        for t = 0 to n - 1 do
            let count = double (t + 1)
            average <- average + (combined[t] - average) / count
            for i = 0 to m - 1 do means[i] <- means[i] + (returns[t,i] - means[i]) / count
        let covariance = Array2D.zeroCreate m m
        let correlation = Array2D.zeroCreate m m
        let cross = Array.zeroCreate m
        let scale = double periodsPerYear / double (n - 1)
        let mutable squares = 0.0
        for t = 0 to n - 1 do
            let p = combined[t] - average
            squares <- squares + p * p
            for i = 0 to m - 1 do
                let x = returns[t,i] - means[i]
                cross[i] <- cross[i] + p * x
                for j = 0 to i do
                    covariance[i,j] <- covariance[i,j] + x * (returns[t,j] - means[j])
        let check value =
            if not (Double.IsFinite value) then raise (ArithmeticException("Portfolio covariance outside numerical range."))
            value
        let measured = check (sqrt (squares * scale))
        let mutable grossRisk = 0.0
        for i = 0 to m - 1 do
            for j = 0 to i do
                let value = check (covariance[i,j] * scale)
                covariance[i,j] <- value
                covariance[j,i] <- value
            grossRisk <- check (grossRisk + abs (double weights[i]) * sqrt covariance[i,i])
        // An exact hedge in decimal weights can leave a few ulps of cancellation
        // noise in the double dot products. Never divide contributions by that residue.
        let noise = cancellationLimit m * grossRisk
        let volatility = if measured <= noise then 0.0 else measured
        for i = 0 to m - 1 do
            for j = 0 to i do
                if covariance[i,i] > 0.0 && covariance[j,j] > 0.0 then
                    let value = covariance[i,j] / sqrt covariance[i,i] / sqrt covariance[j,j]
                    let coefficient = Nullable(Math.Clamp(check value, -1.0, 1.0))
                    correlation[i,j] <- coefficient
                    correlation[j,i] <- coefficient
        { Observations = n; AnnualCovariance = covariance; Correlation = correlation; AnnualVolatility = volatility
          VolatilityContributions =
            Array.init m (fun i ->
                if volatility = 0.0 then Nullable()
                else Nullable(check (double weights[i] * cross[i] * scale / volatility))) }

    /// The existing account stress adapter quotes percentage points and maintenance fractions.
    let Linear (value: decimal, changePercent: decimal, maintenanceRate: Nullable<decimal>) =
        let stressed = value * (1m + changePercent / 100m)
        let maintenance x =
            if maintenanceRate.HasValue then Nullable(abs x * maintenanceRate.Value) else Nullable()
        { Stressed = stressed; Change = stressed - value
          Maintenance = maintenance value; StressedMaintenance = maintenance stressed }

    /// Solve H(m) = H(0) + m * (net - rate-weighted gross) on the positive-price domain.
    let Reverse (headroom: Nullable<decimal>, net: decimal, weightedGross: decimal, linearCount: int) =
        let outcome status change = { Status = status; Change = change }
        if not headroom.HasValue then outcome "HeadroomUnavailable" (Nullable())
        elif headroom.Value < 0m then outcome "AlreadyBelowModeledMaintenance" (Nullable())
        elif linearCount = 0 then outcome "NoLinearExposure" (Nullable())
        elif headroom.Value = 0m then outcome "AtModeledMaintenance" (Nullable 0m)
        elif net = weightedGross then outcome "NoBreachFromUniformMove" (Nullable())
        else
            let move = -headroom.Value / (net - weightedGross)
            if move <= -1m then outcome "NoBreachBeforePricesReachZero" (Nullable())
            elif move < 0m then outcome "BreachOnUniformFall" (Nullable move)
            else outcome "BreachOnUniformRise" (Nullable move)

    let Drawdown (peak: decimal, equity: decimal, limit: decimal) =
        if peak <= 0m then invalidArg (nameof peak) "Expected a positive high-water mark."
        if limit <= 0m || limit > 1m then invalidArg (nameof limit) "Expected a drawdown limit in (0, 1]."
        let fraction = max 0m ((peak - equity) / peak)
        { Fraction = fraction; Limit = limit; Breached = fraction >= limit }
