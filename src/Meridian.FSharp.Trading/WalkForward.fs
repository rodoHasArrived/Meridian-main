namespace Meridian.FSharp.Trading

open System

/// The optimizer sees training scores only. Preserve the original parameter-grid
/// order on ties, then compare stable labels when the grid location is unknown.
[<Sealed>]
type TrainingSelection() =
    let mutable score = Double.NaN
    let mutable ordinal = Int32.MaxValue
    let mutable name = String.Empty

    member _.Consider(objective: double, gridIndex: int, label: string) =
        let preferred =
            not (Double.IsNaN objective)
            && (Double.IsNaN score || objective > score
                || (objective = score &&
                    (gridIndex < ordinal || (gridIndex = ordinal && String.CompareOrdinal(label, name) < 0))))
        if preferred then
            score <- objective
            ordinal <- gridIndex
            name <- label
        preferred

    member _.Objective = score

/// Stitched walk-forward results retain their historical 365-day, population-deviation
/// convention. No capital, date, or return from the training set enters this stream.
[<Sealed>]
type OutOfSampleSeries(annualRiskFreeRate: double) =
    do
        if not (Double.IsFinite annualRiskFreeRate) then
            invalidArg (nameof annualRiskFreeRate) "Expected a finite annual rate."
    let mutable first, last, previous = -1, -1, -1
    let mutable growth, peak, drawdown = 1.0, 1.0, 0.0
    let mutable returns = ReturnMoments()

    member _.BeginWindow(trainFrom: DateOnly, trainTo: DateOnly, testFrom: DateOnly, testTo: DateOnly) =
        if trainFrom > trainTo || trainTo >= testFrom || testFrom > testTo || testFrom.DayNumber <= last then
            invalidArg (nameof testFrom) "Training must precede the test, and test windows must not overlap."
        first <- testFrom.DayNumber
        last <- testTo.DayNumber

    member _.Add(date: DateOnly, dailyReturn: double) =
        if date.DayNumber < first || date.DayNumber > last || date.DayNumber <= previous then
            invalidArg (nameof date) "Expected a strictly increasing observation inside the current test window."
        // Windows are funded separately. Negative wealth must never compound into a gain.
        if not (Double.IsFinite dailyReturn) || dailyReturn < -1.0 then
            invalidArg (nameof dailyReturn) "Stitched returns must be finite and cannot lose more than 100%."
        let next = growth * (1.0 + dailyReturn)
        if not (Double.IsFinite next) then raise (ArithmeticException("Cumulative return outside numerical range."))
        growth <- next
        previous <- date.DayNumber
        peak <- max peak growth
        drawdown <- max drawdown ((peak - growth) / peak)
        returns.Add(dailyReturn - annualRiskFreeRate / 365.0)

    member _.Count = returns.Count
    member _.TotalReturn = growth - 1.0
    member _.AnnualizedReturn =
        if returns.Count = 0 then invalidOp "No test observations."
        if growth > 0.0 then Math.Pow(growth, 365.0 / double returns.Count) - 1.0 else -1.0

    member _.MaxDrawdown = drawdown
    member _.Sharpe =
        if returns.Count < 2 then 0.0
        else
            let deviation = returns.SampleDeviation * sqrt (double (returns.Count - 1) / double returns.Count)
            if deviation < 1e-10 then 0.0 else returns.Mean / deviation * sqrt 365.0
