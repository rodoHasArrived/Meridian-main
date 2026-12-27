namespace Meridian.FSharp.Pricing

open System

[<RequireQualifiedAccess>]
module Normal =
    [<CompiledName("Density")>]
    let density x = exp (-0.5 * x * x) / sqrt (2.0 * Math.PI)

    /// Preserve the public SDK's standalone Abramowitz and Stegun 26.2.17
    /// approximation, including its error budget of 7.5e-8.
    [<CompiledName("ApproximateCdf")>]
    let approximateCdf (x: double) =
        let t = 1.0 / (1.0 + 0.2316419 * abs x)
        let poly = t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))))
        let result = 1.0 - density x * poly
        if x >= 0.0 then result else 1.0 - result

    // Laplace continued fraction for Mills' ratio. Convergence is slower
    // nearer the center. The extra terms preserve relative tail accuracy.
    let private inverseMills z =
        let terms = if z >= 6.0 then 16 elif z >= 4.0 then 32 else 48
        let mutable denominator = z
        for i = terms downto 1 do denominator <- z + double i / denominator
        denominator

    /// Hart et al. 5666 as described by West, Better Approximations to Cumulative
    /// Normal Functions. Both branches evaluate the small tail directly. Switching
    /// from a low-precision body to an accurate tail can reverse price monotonicity.
    [<CompiledName("Cdf")>]
    let cdf (x: double) =
        let z = abs x
        let tail =
            if z >= 39.0 then 0.0 // Below the smallest positive double.
            elif z >= 3.0 then density z / inverseMills z
            else
                let numerator =
                    (((((0.0352624965998911 * z + 0.700383064443688) * z + 6.37396220353165) * z
                       + 33.912866078383) * z + 112.079291497871) * z + 221.213596169931) * z + 220.206867912376
                let denominator =
                    ((((((0.0883883476483184 * z + 1.75566716318264) * z + 16.064177579207) * z
                        + 86.7807322029461) * z + 296.564248779674) * z + 637.333633378831) * z
                     + 793.826512519948) * z + 440.413735824752
                exp (-0.5 * z * z) * numerator / denominator
        if x >= 0.0 then 1.0 - tail else tail

    /// Invert the smaller tail directly. In the subnormal range compare log
    /// probabilities so the lower bracket cannot collapse to zero by underflow.
    [<CompiledName("Quantile")>]
    let quantile (probability: double) =
        if not (probability > 0.0 && probability < 1.0) then
            raise (ArgumentOutOfRangeException(nameof probability, probability, "Expected a probability strictly between 0 and 1."))
        if probability = 0.5 then 0.0
        else
            let tail = min probability (1.0 - probability)
            let logSpace = tail < 1e-300
            let target = if logSpace then log tail else tail
            // All positive binary64 probabilities are covered at 39 standard deviations.
            let mutable low = -39.0
            let mutable high = if logSpace then -8.0 else 0.0
            let mutable x = (low + high) * 0.5
            while low < x && x < high do
                let value =
                    if logSpace then -0.5 * x * x - 0.5 * log (2.0 * Math.PI) - log (inverseMills (-x))
                    else cdf x
                if value < target then low <- x else high <- x
                x <- (low + high) * 0.5
            if probability < 0.5 then x else -x
