namespace Meridian.FSharp.Risk

open System

/// UnitPower is zero for standardized quantities. Missing values carry a reason, never a sentinel number.
[<Struct>]
type DistributionMetric =
    { Value: Nullable<double>
      UnitPower: int
      Status: string
      Reason: string }

/// Arrays are indexed by order minus one. Counts refer to input rows, including duplicate atoms.
type DistributionSummary =
    { Method: string
      Convention: string
      Weighting: string
      Unit: string
      Horizon: string
      Count: Nullable<int>
      PositiveSupport: Nullable<int>
      WeightTotal: Nullable<double>
      Order: int
      Raw: DistributionMetric array
      Central: DistributionMetric array
      Cumulants: DistributionMetric array
      StandardDeviation: DistributionMetric
      Skewness: DistributionMetric
      Kurtosis: DistributionMetric
      ExcessKurtosis: DistributionMetric }

[<RequireQualifiedAccess>]
type Dependence =
    | Unknown = 0
    | Independent = 1
    | Dependent = 2

/// Descriptive population moments and finite order Bell recurrences, through order four only.
[<RequireQualifiedAccess>]
module Distribution =
    [<Literal>]
    let Version = "distribution/1"

    let private missing power reason =
        { Value = Nullable(); UnitPower = power; Status = "Unavailable"; Reason = reason }

    let private metric power x =
        if Double.IsFinite x then
            { Value = Nullable x; UnitPower = power; Status = "Available"; Reason = null }
        else missing power "Outside numeric range"

    let private standardized numerator ratio =
        if ratio = 0.0 && numerator <> 0.0 then missing 0 "Underflow"
        else metric 0 ratio

    let private rescale power shift value =
        let x = Math.ScaleB(value, shift)
        if x = 0.0 && value <> 0.0 then missing power "Underflow"
        else metric power x

    let private labels unitName horizon =
        ArgumentException.ThrowIfNullOrWhiteSpace unitName
        ArgumentException.ThrowIfNullOrWhiteSpace horizon

    let private summary unitName horizon convention weighting raw central (k: DistributionMetric array) sd skew kurt excess =
        { Method = Version; Unit = unitName; Horizon = horizon
          Convention = convention; Weighting = weighting; Order = k.Length
          Count = Nullable(); PositiveSupport = Nullable(); WeightTotal = Nullable()
          Raw = raw; Central = central; Cumulants = k
          StandardDeviation = sd; Skewness = skew; Kurtosis = kurt; ExcessKurtosis = excess }

    // Neumaier compensation retains small terms even when the next addend is larger than the sum.
    [<Struct>]
    type private Sum =
        val mutable Total: double
        val mutable Error: double
        member s.Add(x: double) =
            let t = s.Total + x
            s.Error <- s.Error + (if abs s.Total >= abs x then (s.Total - t) + x else (x - t) + s.Total)
            s.Total <- t
        member s.Value = s.Total + s.Error
        member s.Residual = (s.Total - s.Value) + s.Error

    let private exponent x = if x = 0.0 then 0 else Math.ILogB x

    let private describe (values: double array) (weights: double array) unitName horizon =
        labels unitName horizon
        ArgumentNullException.ThrowIfNull values
        let n = values.Length
        let weighted = not (isNull weights)
        if weighted && weights.Length <> n then invalidArg "weights" "Supply one mass per observation."
        let mutable total = Sum()
        let mutable support = 0
        let mutable largest, anchor = 0.0, 0.0
        let mutable low, high = Double.MaxValue, Double.MinValue
        for i = 0 to n - 1 do
            let x = values[i]
            let w = if weighted then weights[i] else 1.0
            if not (Double.IsFinite x && Double.IsFinite w && w >= 0.0) then
                invalidArg "values" "Expected finite observations and finite nonnegative masses."
            if w > 0.0 then
                support <- support + 1
                total.Add w
                if w > largest then
                    largest <- w
                    anchor <- x
                low <- min low x
                high <- max high x
        if weighted && (support = 0 || not (Double.IsFinite total.Value)) then
            invalidArg "weights" "Expected a positive finite total mass."
        let result =
            if n = 0 then
                let absent power = missing power "No observations"
                let empty () = Array.init 4 (fun i -> absent (i + 1))
                summary unitName horizon "Empirical population (N)" "Equal" (empty()) (empty()) (empty())
                    (absent 1) (absent 0) (absent 0) (absent 0)
            else
                // Power-of-two scaling avoids both overflow on opposite extremes and rounding
                // away a small spread. A dominant mass must not acquire a spurious deviation
                // when the remaining mass is smaller than an ulp of the total.
                let e = exponent (max (abs low) (abs high))
                let origin = if weighted then Math.ScaleB(anchor, -e)
                             elif low < 0.0 && high > 0.0 then 0.0
                             else Math.ScaleB(low, -e)
                // Give very small masses room to contribute before division. The largest
                // scaled weight is below 2^513. Even summing 2^31 bounded fourth powers
                // stays far below the binary64 maximum.
                let weightShift = if weighted then 512 - exponent largest else 0
                let mutable normalized, magnitudes = Sum(), Sum()
                let mutable rawFirstLost, rawCubeLost = false, false
                let mutable first, shifted, second, third, fourth = Sum(), Sum(), Sum(), Sum(), Sum()
                for i = 0 to n - 1 do
                    if not weighted || weights[i] > 0.0 then
                        let w = if weighted then Math.ScaleB(weights[i], weightShift) else 1.0
                        let x = Math.ScaleB(values[i], -e)
                        if w = 0.0 || (x = 0.0 && values[i] <> 0.0) then
                            raise (ArithmeticException("Observation or mass lost in normalization."))
                        normalized.Add w
                        let wx = w * x
                        if wx = 0.0 && x <> 0.0 then rawFirstLost <- true
                        first.Add wx
                        if weighted then magnitudes.Add(abs wx)
                        shifted.Add(w * (x - origin))
                        second.Add(wx * x)
                        let cube = wx * x * x
                        if cube = 0.0 && x <> 0.0 then rawCubeLost <- true
                        third.Add cube
                        fourth.Add(cube * x)
                let mass = normalized.Value
                // If signs cancel substantially, subtracting an endpoint may drop small
                // observations. Use the compensated unshifted sum in that case.
                let origin, mean =
                    if weighted && abs first.Value <= 0.5 * magnitudes.Value then 0.0, first.Value / mass
                    else origin, shifted.Value / mass
                // Scale the spread independently. For adjacent large observations and
                // subnormal probabilities, multiplying the mass by an unscaled squared
                // deviation would lose even a representable variance.
                let deviation x = Math.ScaleB(x, -e) - origin - mean
                let spread = max (abs (deviation low)) (abs (deviation high))
                let shift = min 0 (exponent spread)
                let factor = Math.ScaleB(1.0, -shift)
                let ce = e + shift
                // When one ulp of the fourth unit power is subnormal, retain first-order
                // rounding terms of the center and of each product before rounding.
                let refine = 4 * ce - 52 < -1022
                let meanResidual =
                    if refine then
                        let sum = if origin = 0.0 then first else shifted
                        (Math.FusedMultiplyAdd(-mean, mass, sum.Value) + sum.Residual - mean * normalized.Residual) / mass
                    else 0.0
                let mutable m2, m3, m4 = Sum(), Sum(), Sum()
                for i = 0 to n - 1 do
                    if not weighted || weights[i] > 0.0 then
                        let w = if weighted then Math.ScaleB(weights[i], weightShift) else 1.0
                        let offset = Math.ScaleB(values[i], -e) - origin
                        let d = offset - mean
                        // TwoDiff residual: the mean may be smaller than an ulp of an extreme.
                        // Its linear contribution matters when opposite cubes nearly cancel.
                        let b = offset - d
                        let residual = (offset - (d + b)) + (b - mean)
                        let d, residual = d * factor, (residual - meanResidual) * factor
                        let wd = w * d
                        let square = wd * d
                        let cube = square * d
                        let fourth = cube * d
                        m2.Add square
                        m3.Add cube
                        m4.Add fourth
                        if refine then
                            let e2 = Math.FusedMultiplyAdd(wd, d, -square) + Math.FusedMultiplyAdd(w, d, -wd) * d + 2.0 * wd * residual
                            let e3 = Math.FusedMultiplyAdd(square, d, -cube) + e2 * d + square * residual
                            let e4 = Math.FusedMultiplyAdd(cube, d, -fourth) + e3 * d + cube * residual
                            m2.Add e2
                            m3.Add e3
                            m4.Add e4
                        else m3.Add(3.0 * square * residual)
                // A normalized moment may be subnormal (or vanish) even when its
                // dimensional value is quite ordinary. Divide significands first.
                let average power scale sum =
                    let quotient = sum / mass
                    if sum <> 0.0 && (quotient = 0.0 || Double.IsSubnormal quotient) then
                        let a, b = exponent sum, exponent mass
                        rescale power (power * scale + a - b) (Math.ScaleB(sum, -a) / Math.ScaleB(mass, -b))
                    else rescale power (power * scale) quotient
                let raw = [|first.Value; second.Value; third.Value; fourth.Value|]
                          |> Array.mapi (fun i v -> average (i + 1) e v)
                if low = high then raw[0] <- metric 1 low
                elif rawFirstLost then raw[0] <- missing 1 "Underflow"
                if rawCubeLost then raw[2] <- missing 3 "Underflow"
                let v = m2.Value / mass
                let center r x =
                    if low <> high && x = 0.0 && r % 2 = 0 then missing r "Underflow"
                    else average r ce x
                let central = [|metric 1 0.0; center 2 m2.Value; center 3 m3.Value; center 4 m4.Value|]
                // Retain the low parts of the compensated sums through m4 - 3*m2^2/mass.
                // Fused products expose the division and product residuals before cancellation.
                let fourthCumulant =
                    let correction = Math.FusedMultiplyAdd(-v, mass, m2.Value) + m2.Residual - v * normalized.Residual
                    let p = v * m2.Value
                    let error = Math.FusedMultiplyAdd(v, m2.Value, -p) + v * (m2.Residual + correction)
                    Math.FusedMultiplyAdd(-3.0, p, m4.Value) + (m4.Residual - 3.0 * error)
                let k4 = if central[3].Value.HasValue then average 4 ce fourthCumulant else central[3]
                let k = [|raw[0]; central[1]; central[2]; k4|]
                let shape numerator x =
                    if low = high then missing 0 "Zero variance"
                    elif m2.Value <= 0.0 || m4.Value <= 0.0 then missing 0 "Underflow"
                    else standardized numerator x
                let sigma = if Double.IsNormal v then sqrt v else sqrt m2.Value / sqrt mass
                let fourthRatio x = shape x (x / m2.Value / sigma / sigma)
                let sd = if low <> high && sigma = 0.0 then missing 1 "Underflow" else rescale 1 ce sigma
                summary unitName horizon (if weighted then "Finite probability law" else "Empirical population (N)")
                    (if weighted then "Normalized masses" else "Equal") raw central k sd
                    (shape m3.Value (m3.Value / m2.Value / sigma)) (fourthRatio m4.Value) (fourthRatio fourthCumulant)
        { result with Count = Nullable n; PositiveSupport = Nullable support; WeightTotal = Nullable total.Value }

    let Describe (values, unitName, horizon) = describe values null unitName horizon

    /// Zero-mass atoms must be finite but do not affect scale, support or moments.
    let DescribeWeighted (values, weights: double array, unitName, horizon) =
        ArgumentNullException.ThrowIfNull weights
        describe values weights unitName horizon

    let private coefficients = [| [|1.|]; [|1.; 1.|]; [|1.; 2.; 1.|]; [|1.; 3.; 3.; 1.|] |]

    let private bell fromRaw order (input: double array) =
        // m0 = 1. The last term is k[r], moved to the other side in the inverse.
        let m, k = Array.zeroCreate (order + 1), Array.zeroCreate (order + 1)
        m[0] <- 1.0
        for r = 1 to order do
            let mutable terms = Sum()
            for j = 1 to r - 1 do
                terms.Add(coefficients[r-1][j-1] * k[j] * m[r-j])
            // For centered laws the only fourth-order correction is 3v².
            // Fuse the subtraction/addition if that product alone overflowed.
            let centeredOverflow = r = 4 && k[1] = 0.0 && not (Double.IsFinite terms.Value)
            if fromRaw then
                m[r] <- input[r-1]
                k[r] <- if centeredOverflow then Math.FusedMultiplyAdd(-3.0 * k[2], k[2], m[r])
                        else m[r] - terms.Value
                if not (Double.IsFinite k[r]) then invalidArg "input" "Raw moments are outside conversion range."
            else
                k[r] <- input[r-1]
                m[r] <- if centeredOverflow then Math.FusedMultiplyAdd(3.0 * k[2], k[2], k[r])
                        else k[r] + terms.Value
        m, k

    // Derived laws may still have accurate standardized moments after the dimensional
    // powers have rounded to subnormals. Supplied tuples always use their own ratios.
    let private convert fromRaw ratio order (input: double array) unitName horizon =
        labels unitName horizon
        ArgumentNullException.ThrowIfNull input
        if order < 1 || order > 4 || input.Length <> order || not (Array.forall Double.IsFinite input) then
            invalidArg "input" "Supply exactly orders 1 through the requested order (1 to 4), all finite."
        if fromRaw && ((order >= 2 && (input[1] < 0.0 || (input[1] = 0.0 && input[0] <> 0.0))) ||
                       (order = 4 && (input[3] < 0.0 || (input[3] = 0.0 && input[1] <> 0.0)))) then
            invalidArg "input" "Even raw moments must be positive unless the law is concentrated at zero."
        let m, k = bell fromRaw order input
        let raw = Array.init order (fun i -> metric (i+1) m[i+1])
        let cumulants = Array.init order (fun i -> metric (i+1) k[i+1])
        let central = Array.copy cumulants
        central[0] <- metric 1 0.0
        let absent power = missing power "Order not supplied"
        let mutable sd, skew, kurt, excess = absent 1, absent 0, absent 0, absent 0
        if order >= 2 then
            let v = k[2]
            if v < 0.0 || (v = 0.0 && Array.exists ((<>) 0.0) k[3..]) then
                invalidArg "input" "Negative variance or nonconstant moments at zero variance."
            sd <- metric 1 (sqrt v)
            if order = 4 then
                let product = 3.0 * v * v
                let fourth = if Double.IsFinite product then k[4] + product
                             else Math.FusedMultiplyAdd(3.0 * v, v, k[4])
                central[3] <- if fourth = 0.0 && v > 0.0 then missing 4 "Underflow" else metric 4 fourth
            if not fromRaw then
                // Positive even moments cannot vanish unless the law is concentrated at zero.
                if order >= 3 && m[3] = 0.0 && k[1] <> 0.0 && k[3] = 0.0 then
                    raw[2] <- missing 3 "Underflow"
                for r in [2; 4] do
                    if r <= order && m[r] = 0.0 && (v > 0.0 || k[1] <> 0.0) then
                        raw[r-1] <- missing r "Underflow"
            if v = 0.0 then
                let flat = missing 0 "Zero variance"
                skew <- flat
                kurt <- flat
                excess <- flat
            elif order >= 3 then
                let s = ratio 3 (k[3] / v / sqrt v)
                skew <- standardized k[3] s
                if order = 4 then
                    let ex = ratio 4 (k[4] / v / v)
                    // Pearson's inequality, allowing 64 binary64 roundoff units in the comparison only.
                    let lower = s * s - 2.0
                    let tolerance = 64.0 * 2.220446049250313e-16
                    let inconsistent =
                        if Double.IsPositiveInfinity lower && Double.IsPositiveInfinity ex then
                            // Both standardized sides overflow on some legitimate rare events.
                            // Compare |k3| / sqrt(v) <= sqrt(k4 + 2 v^2) instead. Here k4 > 0
                            // and 2 v^2 is below an ulp of k4 because k4 / v^2 overflowed.
                            abs k[3] / sqrt v > sqrt k[4] * (1.0 + tolerance)
                        else
                            not (Double.IsFinite lower) || ex < lower - tolerance * max 1.0 (abs lower)
                    if inconsistent then invalidArg "input" "Fourth moment is inconsistent with skewness."
                    kurt <- metric 0 (ex + 3.0)
                    excess <- standardized k[4] ex
        summary unitName horizon "Supplied population moments" "Analytical" raw central cumulants sd skew kurt excess

    let FromRawMoments (order, moments, unitName, horizon) = convert true (fun _ x -> x) order moments unitName horizon
    let FromCumulants (order, cumulants, unitName, horizon) = convert false (fun _ x -> x) order cumulants unitName horizon

    let private required (m: DistributionMetric) =
        if not m.Value.HasValue then invalidArg "input" "All requested cumulants must be available."
        m.Value.Value

    let private validate (input: DistributionSummary) =
        ArgumentNullException.ThrowIfNull input
        labels input.Unit input.Horizon
        let complete (items: DistributionMetric array) = not (isNull items) && items.Length = input.Order
        if input.Order < 1 || input.Order > 4 || not (complete input.Raw && complete input.Central && complete input.Cumulants) then
            invalidArg "input" "Require complete summaries of order one through four."

    // Rebuild a small dimensional power from its standardized value without losing
    // precision in the intermediate products. Round only the final rescaling.
    let private power r sigma z =
        let e, f = exponent sigma, exponent z
        let scaled = Math.ScaleB(sigma, -e)
        let mutable product = Math.ScaleB(z, -f)
        for _ = 1 to r do product <- product * scaled
        product, e * r + f

    let private dimensional r sigma z =
        let x, shift = power r sigma z
        rescale r shift x

    let private tiny (item: DistributionMetric) =
        if item.Value.HasValue then Double.IsSubnormal item.Value.Value else item.Reason = "Underflow"

    // A shifted raw power can be ordinary even if its centered counterpart is
    // unrepresentable. Evaluate the same Bell recurrence in units of the larger
    // of the mean and deviation, before applying the final unit power.
    let private recoverRaw (d: DistributionSummary) =
        let mu, sd = d.Cumulants[0].Value.Value, d.StandardDeviation.Value
        if mu = 0.0 then Array.blit d.Central 1 d.Raw 1 (d.Order - 1)
        elif sd.HasValue && Double.IsNormal sd.Value &&
             (d.Raw |> Array.exists (fun x -> tiny x || not x.Value.HasValue)) then
            let e = exponent (max (abs mu) sd.Value)
            let s = Math.ScaleB(sd.Value, -e)
            let normalized = [|Math.ScaleB(mu, -e); s * s; 0.0; 0.0|]
            let mutable n = 2
            if d.Skewness.Value.HasValue then
                normalized[2] <- d.Skewness.Value.Value * s * s * s
                n <- 3
                if d.ExcessKurtosis.Value.HasValue then
                    normalized[3] <- d.ExcessKurtosis.Value.Value * s * s * s * s
                    n <- 4
            let moments, _ = bell false n normalized
            for r = 2 to min n d.Order do
                if Double.IsFinite moments[r] && moments[r] <> 0.0 && (tiny d.Raw[r-1] || not d.Raw[r-1].Value.HasValue) then
                    d.Raw[r-1] <- rescale r (e * r) moments[r]
        d

    /// Coefficients are expressed in the stated input unit (a is dimensionless).
    let AffineTransform (input: DistributionSummary, a: double, b: double) =
        validate input
        if input.Count = Nullable 0 then invalidArg "input" "Cannot transform absent observations."
        if not (Double.IsFinite a && Double.IsFinite b) then invalidArg "a" "Expected finite coefficients."
        let sd = input.StandardDeviation
        let reflect (m: DistributionMetric) =
            if a < 0.0 && m.Value.HasValue then metric 0 (-m.Value.Value) else m
        let skew = reflect input.Skewness
        let transform (fourth: DistributionMetric) i (item: DistributionMetric) =
            if a = 0.0 then metric (i+1) (if i = 0 then b else 0.0)
            elif i = 0 && not item.Value.HasValue then item
            elif i = 0 then
                let x = Math.FusedMultiplyAdd(a, item.Value.Value, b)
                if b = 0.0 && x = 0.0 && item.Value.Value <> 0.0 then missing 1 "Underflow"
                else metric 1 x
            else
                let normalized = if i = 1 then metric 0 1.0 elif i = 2 then skew else fourth
                let sigma = sd.Value.GetValueOrDefault(nan) * abs a
                if tiny item && sd.Value.HasValue && Double.IsNormal sd.Value.Value &&
                   sigma > 0.0 && Double.IsFinite sigma && normalized.Value.HasValue then
                    dimensional (i+1) sigma normalized.Value.Value
                elif item.Value.HasValue then dimensional (i+1) a item.Value.Value
                else item
        let k = input.Cumulants |> Array.mapi (transform input.ExcessKurtosis)
        let prefix = k |> Array.takeWhile (fun x -> x.Value.HasValue)
        if prefix.Length = 0 then raise (ArithmeticException("Transformed mean is outside numerical range."))
        let ratio r fallback =
            let known = if r = 3 then skew else input.ExcessKurtosis
            if (tiny k[r-1] || tiny k[1]) && known.Value.HasValue then known.Value.Value else fallback
        let result = convert false ratio prefix.Length (Array.map required prefix) input.Unit input.Horizon
        let raw = Array.init k.Length (fun i -> if i < prefix.Length then result.Raw[i] else missing (i+1) "Unavailable cumulant")
        let central = Array.mapi (transform input.Kurtosis) input.Central
        central[0] <- metric 1 0.0
        let deviation =
            if a = 0.0 then result.StandardDeviation
            elif not sd.Value.HasValue then sd
            elif Double.IsSubnormal sd.Value.Value && abs a <> 1.0 then missing 1 "Subnormal source deviation"
            elif sd.Value.Value <> 0.0 && sd.Value.Value * a = 0.0 then missing 1 "Underflow"
            else metric 1 (sd.Value.Value * abs a)
        { input with Raw = raw; Central = central; Cumulants = k; StandardDeviation = deviation
                     Skewness = if a = 0.0 then result.Skewness else skew
                     Kurtosis = if a = 0.0 then result.Kurtosis else input.Kurtosis
                     ExcessKurtosis = if a = 0.0 then result.ExcessKurtosis else input.ExcessKurtosis }
        |> recoverRaw

    // Add aligned significands before rounding back to the unit. This also handles
    // two opposite subnormal contributions and a tiny law plus an ordinary law.
    let private aligned (a, e) (b, f) =
        if a = 0.0 then b, f
        elif b = 0.0 then a, e
        else
            let shift = max e f
            Math.ScaleB(a, e - shift) + Math.ScaleB(b, f - shift), shift

    let CombineIndependent (left: DistributionSummary, right: DistributionSummary, assumption: Dependence) =
        validate left
        validate right
        if assumption <> Dependence.Independent || left.Unit <> right.Unit || left.Horizon <> right.Horizon ||
           left.Order <> right.Order then
            invalidArg "assumption" "Require independence and identical units, horizons and orders."
        let add (x: DistributionMetric) (y: DistributionMetric) =
            if not x.Value.HasValue then x
            elif not y.Value.HasValue then y
            else metric x.UnitPower (x.Value.Value + y.Value.Value)
        let k = Array.map2 add left.Cumulants right.Cumulants
        let x, y = left.StandardDeviation.Value, right.StandardDeviation.Value
        let sigma = if x.HasValue && y.HasValue then Double.Hypot(x.Value, y.Value) else nan
        // A subnormal deviation cannot establish the scale of a sum. With another
        // deviation of at least 2^-537, the larger variance dominates by > 900 bits.
        let usable = Double.IsNormal sigma &&
                     (sigma >= sqrt Double.Epsilon || not (Double.IsSubnormal x.Value || Double.IsSubnormal y.Value))
        let restore r (read: DistributionSummary -> DistributionMetric) =
            let operand (d: DistributionSummary) (other: DistributionMetric) =
                let c, z, sd = d.Cumulants[r-1], read d, d.StandardDeviation.Value.Value
                // For subnormal sd and finite z, |z|*sd^r < 2^-2042 for r >= 3.
                // Its lost digits cannot affect a nonzero representable addend.
                if tiny c && z.Value.HasValue &&
                   (not (Double.IsSubnormal sd) || (other.Value.HasValue && other.Value.Value <> 0.0)) then
                    Some(power r sd z.Value.Value)
                elif c.Value.HasValue then Some(power 0 1.0 c.Value.Value)
                else None
            if k.Length >= r && usable &&
               (tiny k[1] || tiny k[r-1] || tiny left.Cumulants[r-1] || tiny right.Cumulants[r-1]) then
                match operand left right.Cumulants[r-1], operand right left.Cumulants[r-1] with
                | Some x, Some y ->
                    let c, e = aligned x y
                    let divisor, f = power r sigma 1.0
                    k[r-1] <- rescale r e c
                    (rescale 0 (e - f) (c / divisor)).Value |> Option.ofNullable
                | _ -> None
            else None
        let skew = restore 3 (fun d -> d.Skewness)
        let excess = restore 4 (fun d -> d.ExcessKurtosis)
        let smallVariance = k.Length >= 2 && tiny k[1] && usable
        if smallVariance then k[1] <- dimensional 2 sigma 1.0
        let prefix = k |> Array.takeWhile (fun x -> x.Value.HasValue)
        if prefix.Length = 0 then invalidArg "input" "A representable sum of means is required."
        let ratio r fallback = defaultArg (if r = 3 then skew else excess) fallback
        let result = convert false ratio prefix.Length (Array.map required prefix) left.Unit left.Horizon
        let extend (items: DistributionMetric array) =
            Array.init k.Length (fun i -> if i < items.Length then items[i] else missing (i+1) "Unavailable cumulant")
        let raw, central = extend result.Raw, extend result.Central
        let inherited r (fallback: DistributionMetric) =
            if k.Length >= r && prefix.Length < r then missing fallback.UnitPower k[prefix.Length].Reason
            else fallback
        let shape r known fallback =
            match known with Some z -> metric 0 z | None -> inherited r fallback
        for i = 1 to min 2 (k.Length - 1) do central[i] <- k[i]
        excess |> Option.iter (fun z -> central[3] <- dimensional 4 sigma (z + 3.0))
        { result with Order = k.Length; Cumulants = k; Raw = raw; Central = central
                      Weighting = "Independent sum"
                      StandardDeviation = if smallVariance then metric 1 sigma else inherited 2 result.StandardDeviation
                      Skewness = shape 3 skew result.Skewness
                      Kurtosis = shape 4 (Option.map ((+) 3.0) excess) result.Kurtosis
                      ExcessKurtosis = shape 4 excess result.ExcessKurtosis }
        |> recoverRaw
