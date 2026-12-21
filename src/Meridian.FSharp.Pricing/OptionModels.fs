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
        let v =
            if leg.AmericanSteps = 0 then BlackScholes.european leg.Terms
            else BinomialTree.american leg.Terms leg.AmericanSteps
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
