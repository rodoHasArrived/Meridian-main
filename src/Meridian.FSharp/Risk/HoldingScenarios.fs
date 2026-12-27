namespace Meridian.FSharp.Risk

open System
open Meridian.FSharp.Pricing

/// One hypothetical change. PriceReturn is relative (-0.25 is a 25% fall), VolatilityChange is
/// additive (0.15 is fifteen points), RateBps is in basis points and YearsLater is elapsed time.
[<Struct>]
type HoldingMove =
    { PriceReturn: decimal
      VolatilityChange: double
      RateBps: decimal
      YearsLater: double }

/// What one unit of a holding is worth, in the holding's currency.
[<RequireQualifiedAccess>]
type UnitExposure =
    | Share of Price: decimal
    /// Zero steps selects European exercise. The volatility is the one that reproduces the mark.
    | Option of Terms: OptionSpec * AmericanSteps: int

/// Change in value split by factor. Each effect moves that factor alone from today's values, so
/// they do not add up when factors compound: Interaction is what is left, never spread over them.
/// DeltaOnly is what a straight-line estimate would have said about the price move.
[<Struct>]
type MoveEffects =
    { Total: decimal
      Price: decimal
      Volatility: decimal
      Rate: decimal
      Time: decimal
      Interaction: decimal
      DeltaOnly: decimal }

type BreachStatus =
    /// The loss is reached at the reported price move.
    | Reached = 0
    /// The loss is reached before prices move at all.
    | AlreadyReached = 1
    /// The loss is not reached at any step searched. A narrower dip between steps can be missed.
    | NotReached = 2

[<Struct>]
type Breach =
    { Status: BreachStatus
      PriceReturn: Nullable<decimal> }

/// Hypothetical revaluation of single holdings. No position, order or record is read or changed.
[<RequireQualifiedAccess>]
module HoldingScenarios =
    /// A volatility cannot fall to zero, so a fall in volatility stops here.
    [<Literal>]
    let VolatilityFloor = 0.01

    let private changedTerms (terms: OptionSpec) steps (move: HoldingMove) =
        let moved = OptionMove.apply terms move.PriceReturn move.VolatilityChange move.RateBps move.YearsLater
        let kept =
            if move.VolatilityChange < 0.0 then max (min terms.Volatility VolatilityFloor) moved.Volatility
            else moved.Volatility
        let lowest =
            if steps = 0 || moved.Years = 0.0 then 0.0
            else BinomialTree.lowestVolatility moved.Rate moved.DividendYield moved.Years steps
        { moved with Volatility = max kept lowest }

    let private premium terms steps =
        if steps = 0 then (BlackScholes.european terms).Price else BinomialTree.price terms steps

    /// Volatility an option is repriced at after the move; zero for a share.
    let VolatilityUnder (exposure, move: HoldingMove) =
        match exposure with
        | UnitExposure.Share _ -> 0.0
        | UnitExposure.Option (terms, steps) -> (changedTerms terms steps move).Volatility

    /// Whether the option is repriced at a higher volatility than the move asks for, because of the
    /// floor or because a high interest rate leaves the tree a higher minimum.
    let StopsAtFloor (exposure, move: HoldingMove) =
        match exposure with
        | UnitExposure.Share _ -> false
        | UnitExposure.Option (terms, _) ->
            VolatilityUnder(exposure, move) > terms.Volatility + move.VolatilityChange + 1e-12

    /// Value of one unit now, from the model for an option.
    let Value (exposure) =
        match exposure with
        | UnitExposure.Share price -> price
        | UnitExposure.Option (terms, steps) -> decimal (premium terms steps)

    /// Change in the value of one unit, given its value now.
    let Change (exposure, now: decimal, move: HoldingMove) =
        if move.PriceReturn <= -1m || not (Double.IsFinite move.VolatilityChange)
           || not (Double.IsFinite move.YearsLater) || move.YearsLater < 0.0 then
            invalidArg (nameof move) "Expected a price above zero, a finite volatility change and elapsed time of zero or more."
        match exposure with
        | UnitExposure.Share price -> price * move.PriceReturn
        | UnitExposure.Option (terms, steps) -> decimal (premium (changedTerms terms steps move) steps) - now

    /// Option price sensitivity per unit of underlying; one for a share.
    let Delta (exposure) =
        match exposure with
        | UnitExposure.Share _ -> 1m
        | UnitExposure.Option (terms, 0) -> decimal (BlackScholes.european terms).Delta
        | UnitExposure.Option (terms, steps) -> decimal (BinomialTree.american terms steps).Delta

    let Effects (exposure, now: decimal, delta: decimal, move: HoldingMove) =
        let still: HoldingMove = { PriceReturn = 0m; VolatilityChange = 0.0; RateBps = 0m; YearsLater = 0.0 }
        let total = Change(exposure, now, move)
        match exposure with
        | UnitExposure.Share _ ->
            { Total = total; Price = total; Volatility = 0m; Rate = 0m; Time = 0m; Interaction = 0m; DeltaOnly = total }
        | UnitExposure.Option (terms, _) ->
            let alone changed = if changed = still then 0m else Change(exposure, now, changed)
            let price = alone { still with PriceReturn = move.PriceReturn }
            let volatility = alone { still with VolatilityChange = move.VolatilityChange }
            let rate = alone { still with RateBps = move.RateBps }
            let time = alone { still with YearsLater = move.YearsLater }
            { Total = total; Price = price; Volatility = volatility; Rate = rate; Time = time
              Interaction = total - price - volatility - rate - time
              DeltaOnly = delta * decimal terms.Spot * move.PriceReturn }

    /// The price move nearest zero, towards <paramref name="limit"/>, at which the change in value
    /// reaches a loss. Searches in even steps because options can make the loss rise and fall
    /// again, then halves the step that first reaches it. The answer always reaches the loss.
    let FindBreach (change: Func<decimal, decimal>, loss: decimal, limit: decimal, step: decimal) =
        if loss <= 0m || step <= 0m || limit = 0m then invalidArg (nameof loss) "Expected a positive loss and step."
        let reached move = change.Invoke move <= -loss
        if reached 0m then { Status = BreachStatus.AlreadyReached; PriceReturn = Nullable 0m }
        else
            let signed = if limit < 0m then -step else step
            let mutable inside = 0m
            let mutable outside = Nullable<decimal>()
            while not outside.HasValue && abs inside < abs limit do
                let next = if abs (inside + signed) > abs limit then limit else inside + signed
                if reached next then outside <- Nullable next else inside <- next
            if not outside.HasValue then { Status = BreachStatus.NotReached; PriceReturn = Nullable() }
            else
                let mutable answer = outside.Value
                while abs (answer - inside) > 0.000001m do
                    let middle = (answer + inside) / 2m
                    if reached middle then answer <- middle else inside <- middle
                { Status = BreachStatus.Reached; PriceReturn = Nullable answer }
