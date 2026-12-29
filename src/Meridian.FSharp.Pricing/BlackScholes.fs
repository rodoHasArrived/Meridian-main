namespace Meridian.FSharp.Pricing

open System

type OptionKind =
    | Call = 0
    | Put = 1

/// Continuous rates, annualized fractional volatility and year fractions.
[<Struct>]
type OptionSpec =
    { Kind: OptionKind
      Spot: double
      Strike: double
      Rate: double
      DividendYield: double
      Volatility: double
      Years: double }

/// Theta per elapsed year. Vega and rho per 1.0 move. Values are per underlying unit.
[<Struct>]
type OptionValue =
    { Price: double
      Delta: double
      Gamma: double
      Theta: double
      Vega: double
      Rho: double }

type CalibrationStatus =
    | InvalidInput = 0
    | OutsideArbitrageBounds = 1
    | OutsideSearchRange = 2
    | IterationLimit = 3
    | Solved = 4

[<Struct>]
type VolatilityResult =
    { Volatility: Nullable<double>
      Status: CalibrationStatus
      Iterations: int }

[<RequireQualifiedAccess>]
module BlackScholes =
    [<Literal>]
    let MinVolatility = 0.001

    [<Literal>]
    let MaxVolatility = 10.0

    let internal validTerms kind s k r q t =
        (kind = OptionKind.Call || kind = OptionKind.Put)
        && Double.IsFinite s && s > 0.0 && Double.IsFinite k && k > 0.0
        && Double.IsFinite r && Double.IsFinite q && Double.IsFinite t && t >= 0.0

    let internal validate spec =
        if not (validTerms spec.Kind spec.Spot spec.Strike spec.Rate spec.DividendYield spec.Years)
           || not (Double.IsFinite spec.Volatility) || spec.Volatility < 0.0 then
            invalidArg (nameof spec) "Expected finite terms, a positive spot and strike, nonnegative time and volatility."

    let internal checkValue (value: OptionValue) =
        if not (Double.IsFinite value.Price && Double.IsFinite value.Delta && Double.IsFinite value.Gamma
                && Double.IsFinite value.Theta && Double.IsFinite value.Vega && Double.IsFinite value.Rho) then
            raise (ArithmeticException("Option value or sensitivity outside numerical range."))
        value

    let internal direction kind = if kind = OptionKind.Call then 1.0 else -1.0

    let inline private d1 logMoneyness carryT deviation =
        (logMoneyness + carryT) / deviation + 0.5 * deviation

    let inline private priceAndDelta sign spotPV strikePV x deviation =
        let a = sign * Normal.cdf (sign * x)
        let b = sign * Normal.cdf (sign * (x - deviation))
        let intrinsic = max 0.0 (sign * (spotPV - strikePV))
        let upper = if sign > 0.0 then spotPV else strikePV
        // The normal approximation can put deep-tail prices a few ulps beyond the bounds.
        struct (Math.Clamp(spotPV * a - strikePV * b, intrinsic, upper), a, b)

    /// Degenerate exercise is deterministic. At the kink, use zero exercise delta.
    [<CompiledName("European")>]
    let european (spec: OptionSpec) =
        validate spec
        let s = spec.Spot
        let k = spec.Strike
        let r = spec.Rate
        let q = spec.DividendYield
        let t = spec.Years
        let sign = direction spec.Kind
        let discount = exp (-q * t)
        let spotPV = s * discount
        let strikePV = k * exp (-r * t)
        let rootT = sqrt t
        let deviation = spec.Volatility * rootT
        if not (Double.IsFinite spotPV && Double.IsFinite strikePV && Double.IsFinite deviation)
           || spotPV <= 0.0 || strikePV <= 0.0 then
            raise (ArithmeticException("Discounted terms outside numerical range."))
        if t = 0.0 || spec.Volatility = 0.0 then
            let exercise = if sign * (spotPV - strikePV) > 0.0 then sign else 0.0
            checkValue
                { Price = exercise * (spotPV - strikePV)
                  Delta = discount * exercise
                  Gamma = 0.0
                  Theta = if t = 0.0 then 0.0 else exercise * (q * spotPV - r * strikePV)
                  Vega = if t > 0.0 && spotPV = strikePV then spotPV * Normal.density 0.0 * rootT else 0.0
                  Rho = t * strikePV * exercise }
        else
            let x = d1 (log (s / k)) ((r - q) * t) deviation
            let struct (price, a, b) = priceAndDelta sign spotPV strikePV x deviation
            let pdf = Normal.density x
            checkValue
                { Price = price
                  Delta = discount * a
                  Gamma = discount * pdf / (s * deviation)
                  Theta = -spotPV * pdf * spec.Volatility / (2.0 * rootT) + q * spotPV * a - r * strikePV * b
                  Vega = spotPV * pdf * rootT
                  Rho = t * strikePV * b }

    // Scalar entry points retain the SDK's historical degenerate-input conventions.
    let inline private callD1 s k r sigma t =
        d1 (log (s / k)) (r * t) (sigma * sqrt t)

    [<CompiledName("CallPrice")>]
    let callPrice s k r sigma t =
        let x = callD1 s k r sigma t
        if t <= 0.0 || sigma <= 0.0 || s <= 0.0 || k <= 0.0 || Double.IsNaN x then max 0.0 (s - k)
        else
            let struct (price, _, _) = priceAndDelta 1.0 s (k * exp (-r * t)) x (sigma * sqrt t)
            price

    [<CompiledName("CallDelta")>]
    let callDelta s k r sigma t =
        if t <= 0.0 then (if s > k then 1.0 else 0.0)
        else
            let x = callD1 s k r sigma t
            if sigma <= 0.0 || s <= 0.0 || k <= 0.0 || Double.IsNaN x then 0.0 else Normal.cdf x

    [<CompiledName("CallVega")>]
    let callVega s k r sigma t =
        let x = callD1 s k r sigma t
        if t <= 0.0 || sigma <= 0.0 || s <= 0.0 || k <= 0.0 || Double.IsNaN x then 0.0
        else s * Normal.density x * sqrt t

    let private failed status count =
        { Volatility = Nullable(); Status = status; Iterations = count }

    let private solved sigma count =
        { Volatility = Nullable sigma; Status = CalibrationStatus.Solved; Iterations = count }

    // Keep the calibration terms explicit so unoptimized callers need no closure.
    let inline private calibrationError sign spotPV strikePV market moneyness carry deviation =
        let x = d1 moneyness carry deviation
        let struct (price, _, _) = priceAndDelta sign spotPV strikePV x deviation
        struct (price - market, x)

    /// Safeguarded Newton on the European price. Tolerance is in price units.
    [<CompiledName("ImpliedVolatility")>]
    let impliedVolatility kind market spot strike rate dividendYield years tolerance maxIterations =
        if not (validTerms kind spot strike rate dividendYield years) || years = 0.0
           || not (Double.IsFinite market && Double.IsFinite tolerance)
           || tolerance <= 0.0 || maxIterations < 1 then
            failed CalibrationStatus.InvalidInput 0
        else
            let sign = direction kind
            let spotPV = spot * exp (-dividendYield * years)
            let strikePV = strike * exp (-rate * years)
            let upper = if sign > 0.0 then spotPV else strikePV
            let intrinsic = max 0.0 (sign * (spotPV - strikePV))
            let rootT = sqrt years
            let moneyness = log (spot / strike)
            let carry = (rate - dividendYield) * years
            if not (Double.IsFinite spotPV && Double.IsFinite strikePV && Double.IsFinite carry)
               || spotPV <= 0.0 || strikePV <= 0.0 then
                failed CalibrationStatus.InvalidInput 0
            elif market <= intrinsic || market >= upper then
                failed CalibrationStatus.OutsideArbitrageBounds 0
            else
                let mutable low = MinVolatility
                let mutable high = MaxVolatility
                // Only the signs at the endpoints matter. Vega never exceeds
                // S exp(-qT) sqrt(T) / sqrt(2 pi), so integrating from zero
                // bounds time value at the floor without pricing a deep tail.
                let floorBound = intrinsic + 0.4 * spotPV * (low * rootT)
                let lowError =
                    if floorBound < market then floorBound - market
                    else
                        let struct (error, _) =
                            calibrationError sign spotPV strikePV market moneyness carry (low * rootT)
                        error
                // When d1 >= 1 and d2 <= -1, N(d1) and N(-d2) exceed 0.8.
                // In all other cases, or close to either endpoint, price exactly.
                let width = high * rootT
                let x = d1 moneyness carry width
                let other = if sign > 0.0 then strikePV else spotPV
                let capBound = 0.8 * upper - 0.2 * other
                let highError =
                    if x >= 1.0 && x - width <= -1.0 && capBound > market then capBound - market
                    else
                        let struct (price, _, _) = priceAndDelta sign spotPV strikePV x width
                        price - market
                if lowError > 0.0 || highError < 0.0 then failed CalibrationStatus.OutsideSearchRange 0
                elif lowError = 0.0 then solved low 0
                elif highError = 0.0 then solved high 0
                else
                    let mutable sigma = Math.Clamp(sqrt (2.0 * Math.PI / years) * market / spotPV, low, high)
                    let mutable count = 0
                    let mutable answer = failed CalibrationStatus.IterationLimit 0
                    while count < maxIterations && not answer.Volatility.HasValue && low < high do
                        count <- count + 1
                        let struct (error, x) =
                            calibrationError sign spotPV strikePV market moneyness carry (sigma * rootT)
                        if abs error <= tolerance && sigma > MinVolatility && sigma < MaxVolatility then
                            answer <- solved sigma count
                        else
                            if error > 0.0 then high <- sigma else low <- sigma
                            let vega = spotPV * Normal.density x * rootT
                            let next = sigma - error / vega
                            let candidate = if next > low && next < high then next else 0.5 * (low + high)
                            if candidate = sigma then high <- low
                            sigma <- candidate
                    { answer with Iterations = count }
