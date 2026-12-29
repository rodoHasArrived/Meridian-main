namespace Meridian.FSharp.Pricing

open System

/// Cox-Ross-Rubinstein with exercise at each node, continuous carry and O(steps) storage.
[<RequireQualifiedAccess>]
module BinomialTree =
    let private roll (spec: OptionSpec) steps (values: double array) =
        let dt = spec.Years / double steps
        let width = spec.Volatility * sqrt dt
        let carry = (spec.Rate - spec.DividendYield) * dt
        if not (abs carry < width) then
            invalidArg (nameof steps) "Tree requires down < growth < up. Increase steps or review the volatility."
        let p = Double.ExpM1(carry + width) / Double.ExpM1(2.0 * width)
        let discount = exp (-spec.Rate * dt)
        let up, down = exp width, exp (-width)
        let ratio = up * up
        let sign = BlackScholes.direction spec.Kind
        let mutable lowest = spec.Spot * exp (-width * double steps)
        if lowest <= 0.0 || not (Double.IsFinite (spec.Spot * exp (width * double steps))) || down >= up then
            raise (ArithmeticException("Tree outside numerical range."))
        let inline exercise spot = max 0.0 (sign * (spot - spec.Strike))
        let mutable spot = lowest
        for i = 0 to steps do
            values[i] <- exercise spot
            spot <- spot * ratio

        let mutable immediate = false
        let mutable middle, gamma, delta = 0.0, 0.0, 0.0
        for level = steps downto 1 do
            if level = 2 then
                middle <- values[1]
                let upper = (values[2] - middle) / (spec.Spot * (ratio - 1.0))
                let lower = (middle - values[0]) / (spec.Spot * (1.0 - down * down))
                gamma <- 2.0 * (upper - lower) / (spec.Spot * (ratio - down * down))
            elif level = 1 then
                delta <- (values[1] - values[0]) / (spec.Spot * (up - down))
            lowest <- lowest * up
            spot <- if level = 1 then spec.Spot else lowest
            for i = 0 to level - 1 do
                let expected = discount * ((1.0 - p) * values[i] + p * values[i + 1])
                let intrinsic = exercise spot
                if level = 1 then immediate <- intrinsic > expected
                values[i] <- max intrinsic expected
                spot <- spot * ratio
        struct (values[0], delta, gamma, (middle - values[0]) / (2.0 * dt), immediate)

    /// Node-based spot and time sensitivities. Symmetric rate and volatility bumps
    /// stay inside the tree's risk-neutral probability domain.
    [<CompiledName("American")>]
    let american (spec: OptionSpec) steps =
        BlackScholes.validate spec
        if steps < 2 || steps > 2048 then invalidArg (nameof steps) "Use 2 to 2048 tree steps."
        if spec.Years = 0.0 then BlackScholes.european spec
        else
            let values = Array.zeroCreate (steps + 1)
            let struct (price, delta, gamma, theta, immediate) = roll spec steps values
            if immediate then
                { Price = price; Delta = BlackScholes.direction spec.Kind; Gamma = 0.0
                  Theta = 0.0; Vega = 0.0; Rho = 0.0 }
            else
                let value inputs =
                    let struct (v, _, _, _, _) = roll inputs steps values
                    v
                let rootDt = sqrt (spec.Years / double steps)
                let room = spec.Volatility - abs (spec.Rate - spec.DividendYield) * rootDt
                let dv, dr = min 1e-4 (0.5 * room), min 1e-4 (0.5 * room / rootDt)
                let vega = value { spec with Volatility = spec.Volatility + dv } - value { spec with Volatility = spec.Volatility - dv }
                let rho = value { spec with Rate = spec.Rate + dr } - value { spec with Rate = spec.Rate - dr }
                BlackScholes.checkValue
                    { Price = price; Delta = delta; Gamma = gamma; Theta = theta
                      Vega = vega / (2.0 * dv); Rho = rho / (2.0 * dr) }

    /// The premium alone, from the same tree. Scenario grids need no sensitivities.
    [<CompiledName("Price")>]
    let price (spec: OptionSpec) steps =
        BlackScholes.validate spec
        if steps < 2 || steps > 2048 then invalidArg (nameof steps) "Use 2 to 2048 tree steps."
        if spec.Years = 0.0 then (BlackScholes.european spec).Price
        else
            let struct (value, _, _, _, _) = roll spec steps (Array.zeroCreate (steps + 1))
            value

    /// One traversal for strategies that mark and hedge without vega or rho bumps.
    let internal mark spec steps =
        BlackScholes.validate spec
        if steps < 2 || steps > 2048 then invalidArg (nameof steps) "Use 2 to 2048 tree steps."
        let struct (value, delta, _, _, immediate) = roll spec steps (Array.zeroCreate (steps + 1))
        if not (Double.IsFinite value && Double.IsFinite delta) then
            raise (ArithmeticException("Option mark outside numerical range."))
        struct (value, if immediate then BlackScholes.direction spec.Kind else delta)

    /// Volatilities at or below this leave the tree without risk-neutral probabilities.
    [<CompiledName("LowestVolatility")>]
    let lowestVolatility rate dividendYield years steps =
        max BlackScholes.MinVolatility (1.001 * abs (rate - dividendYield) * sqrt (years / double steps))

    /// Bisection on the tree's own premium, so repricing at the answer returns the market price.
    /// Tolerance is in price units. A premium at or below exercise value identifies no volatility.
    [<CompiledName("ImpliedVolatility")>]
    let impliedVolatility kind market spot strike rate dividendYield years steps tolerance =
        let failed status = { Volatility = Nullable(); Status = status; Iterations = 0 }
        if not (BlackScholes.validTerms kind spot strike rate dividendYield years) || years = 0.0
           || steps < 2 || steps > 2048 || not (Double.IsFinite market && Double.IsFinite tolerance) || tolerance <= 0.0 then
            failed CalibrationStatus.InvalidInput
        else
            let intrinsic = max 0.0 (BlackScholes.direction kind * (spot - strike))
            let upper = if kind = OptionKind.Call then spot else strike
            if market <= intrinsic || market >= upper then failed CalibrationStatus.OutsideArbitrageBounds
            else
                let error sigma =
                    price { Kind = kind; Spot = spot; Strike = strike; Rate = rate; DividendYield = dividendYield
                            Volatility = sigma; Years = years } steps - market
                let mutable low = lowestVolatility rate dividendYield years steps
                // Beyond this width the outer nodes leave the numerical range on long maturities.
                let mutable high = min BlackScholes.MaxVolatility (600.0 / sqrt (years * double steps))
                if low >= high || error low > 0.0 || error high < 0.0 then failed CalibrationStatus.OutsideSearchRange
                else
                    let mutable count = 0
                    let mutable answer = failed CalibrationStatus.IterationLimit
                    while count < 200 && not answer.Volatility.HasValue do
                        count <- count + 1
                        let middle = 0.5 * (low + high)
                        let difference = error middle
                        if abs difference <= tolerance || middle <= low || middle >= high then
                            answer <- { Volatility = Nullable middle; Status = CalibrationStatus.Solved; Iterations = count }
                        elif difference > 0.0 then high <- middle
                        else low <- middle
                    answer

/// Resolve exercise once for calibration, marking, scenario prices and sensitivities.
[<RequireQualifiedAccess>]
module OptionPricing =
    [<CompiledName("Steps")>]
    let steps (style: Meridian.Contracts.Domain.Enums.OptionStyle) americanSteps =
        if americanSteps <> 0 && (americanSteps < 2 || americanSteps > 2048) then
            invalidArg (nameof americanSteps) "Use zero for analytic pricing or 2 to 2048 tree steps."
        match style with
        | Meridian.Contracts.Domain.Enums.OptionStyle.European -> 0
        | Meridian.Contracts.Domain.Enums.OptionStyle.American -> americanSteps
        | _ -> invalidArg (nameof style) "Unknown exercise style."

    [<CompiledName("Value")>]
    let value terms steps =
        if steps = 0 then BlackScholes.european terms else BinomialTree.american terms steps

    [<CompiledName("Price")>]
    let price terms steps =
        if steps = 0 then (BlackScholes.european terms).Price else BinomialTree.price terms steps

    [<CompiledName("Mark")>]
    let mark terms steps =
        if steps = 0 || terms.Years = 0.0 then
            let v = value terms steps
            struct (v.Price, v.Delta)
        else BinomialTree.mark terms steps

    [<CompiledName("Calibrate")>]
    let calibrate kind market spot strike rate dividendYield years steps tolerance =
        if steps = 0 then BlackScholes.impliedVolatility kind market spot strike rate dividendYield years tolerance 200
        else BinomialTree.impliedVolatility kind market spot strike rate dividendYield years steps tolerance

/// Zero steps selects European exercise. Each strategy refers to one underlying and currency.
[<Struct>]
type OptionLeg =
    { Terms: OptionSpec
      SignedQuantity: double
      Multiplier: double
      AmericanSteps: int }

[<RequireQualifiedAccess>]
module OptionStrategies =
    [<CompiledName("ValueLeg")>]
    let valueLeg (leg: OptionLeg) =
        if not (Double.IsFinite leg.SignedQuantity && Double.IsFinite leg.Multiplier) || leg.Multiplier <= 0.0 then
            invalidArg (nameof leg) "Expected a finite signed quantity and positive multiplier."
        let units = leg.SignedQuantity * leg.Multiplier
        let v = OptionPricing.value leg.Terms leg.AmericanSteps
        BlackScholes.checkValue
            { Price = units * v.Price; Delta = units * v.Delta; Gamma = units * v.Gamma
              Theta = units * v.Theta; Vega = units * v.Vega; Rho = units * v.Rho }

    [<CompiledName("Value")>]
    let value (legs: OptionLeg array) =
        ArgumentNullException.ThrowIfNull legs
        let mutable total = Unchecked.defaultof<OptionValue>
        for leg in legs do
            let v = valueLeg leg
            total <-
                { Price = total.Price + v.Price; Delta = total.Delta + v.Delta; Gamma = total.Gamma + v.Gamma
                  Theta = total.Theta + v.Theta; Vega = total.Vega + v.Vega; Rho = total.Rho + v.Rho }
        BlackScholes.checkValue total

/// Rectangular grid in [maturity, strike] order. Interpolate total variance
/// linearly in strike then time, with no extrapolation or implicit missing cells.
[<Sealed>]
type VolatilitySurface(strikes: double array, years: double array, volatilities: double[,]) =
    let axis name (numbers: double array) =
        ArgumentNullException.ThrowIfNull numbers
        if numbers.Length = 0 then invalidArg name "Empty grid."
        let inputs = Array.copy numbers
        let mutable last = 0.0
        for point in inputs do
            if not (Double.IsFinite point) || point <= last then invalidArg name "Expected strictly increasing positive knots."
            last <- point
        inputs
    let k, t = axis (nameof strikes) strikes, axis (nameof years) years
    let variance =
        ArgumentNullException.ThrowIfNull volatilities
        if volatilities.GetLength(0) <> t.Length || volatilities.GetLength(1) <> k.Length then
            invalidArg (nameof volatilities) "Expected a rectangular grid indexed by maturity then strike."
        let grid = Array2D.zeroCreate t.Length k.Length
        for i = 0 to t.Length - 1 do
            for j = 0 to k.Length - 1 do
                let vol = volatilities[i,j]
                let total = vol * vol * t[i]
                if vol < 0.0 || not (Double.IsFinite total) || (i > 0 && total < grid[i-1,j]) then
                    invalidArg (nameof volatilities) "Use finite, nonnegative volatilities with nondecreasing total variance."
                grid[i,j] <- total
        grid
    let bracket (xs: double array) x =
        if not (Double.IsFinite x) || x < xs[0] || x > xs[xs.Length - 1] then
            invalidArg (nameof x) "Requested value is outside the grid."
        let idx = Array.BinarySearch(xs, x)
        if idx >= 0 then struct (idx, idx, 0.0)
        else
            let hi = ~~~idx
            struct (hi - 1, hi, (x - xs[hi-1]) / (xs[hi] - xs[hi-1]))

    member _.Interpolate(strike: double, maturityYears: double) =
        let struct (kl, kh, w) = bracket k strike
        let struct (tl, th, u) = bracket t maturityYears
        let inline row i = (1.0 - w) * variance[i,kl] + w * variance[i,kh]
        sqrt (((1.0 - u) * row tl + u * row th) / maturityYears)
