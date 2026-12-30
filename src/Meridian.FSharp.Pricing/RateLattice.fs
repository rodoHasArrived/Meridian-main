namespace Meridian.FSharp.Pricing

open System
open System.Collections.Generic

/// Cash per pricing unit, a whole number of days after the valuation date.
[<Struct>]
type DatedCash = { Day: int; Amount: double }

/// Annual normal volatility and mean reversion of the short rate, both as fractions.
[<Struct>]
type ShortRateModel =
    { NormalVolatility: double
      MeanReversion: double }

/// An irrevocable election made on DecisionDay. Settlement holds every payment from that day
/// onward once elected, including coupons that are paid either way. A holder elects when its
/// settlement is worth more than continuing. An issuer elects when continuing costs it more
/// than settlement plus ExerciseCost, which the holder never receives.
type ExerciseRight =
    { HeldByInvestor: bool
      DecisionDay: int
      Settlement: IReadOnlyList<DatedCash>
      ExerciseCost: double }

type SpreadStatus =
    | Solved = 0
    /// The price exceeds the value at every spread searched, down to -50%.
    | PriceTooHigh = 1
    /// The price is under the value at the highest spread searched, 500% or above.
    | PriceTooLow = 2

[<Struct>]
type SpreadResult =
    { Spread: Nullable<double>
      Status: SpreadStatus }

/// Hull-White trinomial lattice fitted to supplied discount factors. Every payment, decision
/// and settlement day is a level. Time is Actual/365 and spreads compound continuously.
[<Sealed>]
type RateLattice(model: ShortRateModel, days: IEnumerable<int>, maxStepDays: int, discount: Func<int, double>) =
    let grid =
        ArgumentNullException.ThrowIfNull days
        ArgumentNullException.ThrowIfNull discount
        if not (Double.IsFinite model.NormalVolatility && Double.IsFinite model.MeanReversion)
           || model.NormalVolatility <= 0.0 || model.MeanReversion < 0.0 then
            invalidArg (nameof model) "Use a positive normal volatility and nonnegative mean reversion."
        if maxStepDays < 1 then invalidArg (nameof maxStepDays) "Use a positive step."
        let required = SortedSet<int>(days)
        if required.Count = 0 || required.Min < 0 then invalidArg (nameof days) "Require days on or after valuation."
        required.Add 0 |> ignore
        if required.Count = 1 then invalidArg (nameof days) "Require a day after valuation."
        let levels = List<int>()
        let mutable previous = 0
        for day in required do
            let pieces = (day - previous + maxStepDays - 1) / maxStepDays
            for piece = 1 to pieces - 1 do
                levels.Add(previous + int (int64 (day - previous) * int64 piece / int64 pieces))
            levels.Add day
            previous <- day
        levels.ToArray()
    let last = grid.Length - 1
    let years = Array.init last (fun i -> double (grid[i + 1] - grid[i]) / 365.0)

    // Level i spans [low[i], low[i] + size[i]) in units of width[i]. target is the middle branch
    // as an index into the next level. The three probabilities match conditional mean and variance.
    let low, size, width = Array.zeroCreate<int> (last + 1), Array.create (last + 1) 1, Array.zeroCreate<double> (last + 1)
    let target = Array.zeroCreate<int array> last
    let down, middle, up = Array.zeroCreate<double array> last, Array.zeroCreate<double array> last, Array.zeroCreate<double array> last
    let factor = Array.zeroCreate<double array> last
    let observed = Array.create (last + 1) 1.0
    do
        let mutable states = [| 1.0 |]
        for i = 0 to last - 1 do
            let dt, a = years[i], model.MeanReversion
            let decay = exp (-a * dt)
            let variance =
                model.NormalVolatility * model.NormalVolatility
                * (if a * dt < 1e-9 then dt else -Double.ExpM1(-2.0 * a * dt) / (2.0 * a))
            let deviation = sqrt variance
            width[i + 1] <- deviation * sqrt 3.0
            let count = size[i]
            let mean = Array.init count (fun j -> double (low[i] + j) * width[i] * decay)
            let centre = Array.map (fun m -> int (Math.Round(m / width[i + 1]))) mean
            low[i + 1] <- centre[0] - 1
            size[i + 1] <- centre[count - 1] + 2 - low[i + 1]
            target[i] <- Array.map (fun k -> k - low[i + 1]) centre
            let offset = Array.init count (fun j -> (mean[j] - double centre[j] * width[i + 1]) / deviation)
            down[i] <- Array.map (fun e -> (1.0 + e * e - e * sqrt 3.0) / 6.0) offset
            middle[i] <- Array.map (fun e -> (2.0 - e * e) / 3.0) offset
            up[i] <- Array.map (fun e -> (1.0 + e * e + e * sqrt 3.0) / 6.0) offset

            // Fit the drift so the lattice reprices the supplied factor for the next level.
            observed[i + 1] <- discount.Invoke grid[i + 1]
            if not (Double.IsFinite observed[i + 1]) || observed[i + 1] <= 0.0 then
                invalidArg (nameof discount) $"No positive discount factor for day {grid[i + 1]}."
            let shape = Array.init count (fun j -> exp (-double (low[i] + j) * width[i] * dt))
            let mutable total = 0.0
            for j = 0 to count - 1 do total <- total + states[j] * shape[j]
            factor[i] <- Array.map (fun s -> s * observed[i + 1] / total) shape
            let next = Array.zeroCreate size[i + 1]
            for j = 0 to count - 1 do
                let mass, k = states[j] * factor[i][j], target[i][j]
                next[k - 1] <- next[k - 1] + mass * down[i][j]
                next[k] <- next[k] + mass * middle[i][j]
                next[k + 1] <- next[k + 1] + mass * up[i][j]
            states <- next

    let level day =
        let i = Array.BinarySearch(grid, day)
        if i < 0 then invalidArg (nameof day) $"Day {day} is not a lattice level."
        i
    let place (cash: IReadOnlyList<DatedCash>) first =
        ArgumentNullException.ThrowIfNull cash
        let amounts = Dictionary<int, double>()
        for c in cash do
            if c.Day < first || not (Double.IsFinite c.Amount) then
                invalidArg (nameof cash) "Require finite cash on or after the decision and after valuation."
            let i = level c.Day
            amounts[i] <- amounts.GetValueOrDefault i + c.Amount
        amounts
    let back i spread (values: double array) =
        let growth = exp (-spread * years[i])
        Array.init size[i] (fun j ->
            let k = target[i][j]
            growth * factor[i][j] * (down[i][j] * values[k - 1] + middle[i][j] * values[k] + up[i][j] * values[k + 1]))
    let pay (amounts: Dictionary<int, double>) i (values: double array) =
        match amounts.TryGetValue i with
        | true, amount -> for j = 0 to values.Length - 1 do values[j] <- values[j] + amount
        | _ -> ()

    /// The holder loses the whole gain from calling. The part that only covers the issuer's cost
    /// starts abruptly at the boundary, so weight it by the share of the node's cell that is
    /// called. This keeps value continuous in the spread and exact when the cost is zero.
    let elect (right: ExerciseRight) (values: double array) (settlement: double array) =
        if right.HeldByInvestor then
            for j = 0 to values.Length - 1 do values[j] <- max values[j] settlement[j]
        else
            let gain = Array.init values.Length (fun j -> values[j] - settlement[j] - right.ExerciseCost)
            for j = 0 to values.Length - 1 do
                let a, b = max 0 (j - 1), min (values.Length - 1) (j + 1)
                let cell = if a = b then 0.0 else abs (gain[b] - gain[a]) / double (b - a)
                let share =
                    if cell <= 0.0 then (if gain[j] > 0.0 then 1.0 else 0.0)
                    else Math.Clamp(0.5 + gain[j] / cell, 0.0, 1.0)
                values[j] <- values[j] - max gain[j] 0.0 - right.ExerciseCost * share

    /// Present value at valuation of payments after valuation, with every right exercised
    /// optimally by its owner. Payments due on the valuation date are excluded.
    member _.Value(cash: IReadOnlyList<DatedCash>, rights: IReadOnlyList<ExerciseRight>, spread: double) =
        ArgumentNullException.ThrowIfNull rights
        if not (Double.IsFinite spread) then invalidArg (nameof spread) "Expected a finite spread."
        let regular = place cash 1
        let claims =
            [| for right in rights do
                 if right.DecisionDay < 0 || not (Double.IsFinite right.ExerciseCost) || right.ExerciseCost < 0.0 then
                     invalidArg (nameof rights) "Require a decision on or after valuation and a nonnegative cost."
                 let settlement = place right.Settlement (max 1 right.DecisionDay)
                 if settlement.Count = 0 then invalidArg (nameof rights) "Every right needs a settlement."
                 struct (right, level right.DecisionDay, settlement, Seq.max settlement.Keys) |]
        if claims.Length = 0 then
            let mutable total = 0.0
            for payment in regular do
                total <- total + payment.Value * observed[payment.Key] * exp (-spread * double grid[payment.Key] / 365.0)
            total
        else
            let open' = Array.zeroCreate<double array> claims.Length
            let mutable values = Array.zeroCreate size[last]
            for i = last downto 0 do
                if i < last then values <- back i spread values
                pay regular i values
                for c = 0 to claims.Length - 1 do
                    let struct (right, decision, settlement, final) = claims[c]
                    if i <= final && i >= decision then
                        open'[c] <- if i = final then Array.zeroCreate size[i] else back i spread open'[c]
                        pay settlement i open'[c]
                        if i = decision then
                            elect right values open'[c]
                            open'[c] <- null
            values[0]

    /// Constant spread over every lattice rate that reproduces a dirty price. With rights this
    /// is the option-adjusted spread. Without rights it is the static spread to maturity.
    /// An issuer cost can make several spreads fit, because a tighter one triggers an imminent
    /// call. The widest is returned. Issuer rights never add value, so scan down from just above
    /// the static spread, or from higher for investor rights, and bisect the first bracket.
    /// Steps start at 1 bp because the uncalled range below the static spread can be narrow.
    member this.SolveSpread(cash: IReadOnlyList<DatedCash>, rights: IReadOnlyList<ExerciseRight>, price: double) =
        if not (Double.IsFinite price) || price <= 0.0 then invalidArg (nameof price) "Expected a positive price."
        let excess spread = this.Value(cash, rights, spread) - price
        let mutable above =
            if rights.Count = 0 then 0.05
            else this.SolveSpread(cash, Array.empty, price).Spread.GetValueOrDefault 0.05 + 0.0001
        while above < 5.0 && excess above > 0.0 do above <- 2.0 * max above 0.025
        if excess above > 0.0 then { Spread = Nullable(); Status = SpreadStatus.PriceTooLow }
        else
            let mutable step = 0.0001
            let mutable below = above - step
            while below > -0.5 && excess below < 0.0 do
                step <- 1.1 * step
                above <- below
                below <- below - step
            if excess below < 0.0 then { Spread = Nullable(); Status = SpreadStatus.PriceTooHigh }
            else
                for _ = 1 to 40 do
                    let centre = 0.5 * (below + above)
                    if excess centre > 0.0 then below <- centre else above <- centre
                { Spread = Nullable(0.5 * (below + above)); Status = SpreadStatus.Solved }
