namespace Meridian.FSharp.Ledger

open System

/// Independent raw closes can corroborate or lower confidence in the primary.
/// They never replace it. The provider adapter establishes source independence
/// and raw price basis for the same symbol and session before comparison.
[<Struct; RequireQualifiedAccess>]
type CloseComparison =
    | Unavailable
    | InvalidPrice
    | Unrepresentable
    | Compared of DifferencePercent: decimal * Agrees: bool

type MarkStatus =
    | MissingPrice = 0
    | NonPositivePrice = 1
    | Undated = 2
    | Future = 3
    | Stale = 4
    | InsufficientConfidence = 5
    | Current = 6

[<Struct>]
type MarkAssessment =
    { AgeDays: Nullable<int>
      Status: MarkStatus }

module ClosingMarks =
    /// Percent relative to the primary. Compare before rounding for display.
    let Compare (primary: decimal, secondary: Nullable<decimal>, tolerancePercent: decimal) =
        if tolerancePercent <= 0m then invalidArg (nameof tolerancePercent) "Tolerance must be positive."
        if primary <= 0m then CloseComparison.InvalidPrice
        elif not secondary.HasValue then CloseComparison.Unavailable
        elif secondary.Value <= 0m then CloseComparison.InvalidPrice
        else
            try
                // Scale the gap first so even a one-unit gap at Decimal.MaxValue
                // survives division. A very large gap needs the reverse order.
                let gap = abs (secondary.Value - primary)
                let difference =
                    if gap <= Decimal.MaxValue / 100m then gap * 100m / primary
                    else gap / primary * 100m
                CloseComparison.Compared(difference, difference <= tolerancePercent)
            with :? OverflowException -> CloseComparison.Unrepresentable

    /// Calendar-day age belongs to the closing session. Unlike tick skew,
    /// even one day in the future blocks a mark. The ledger adapter owns
    /// confidence enum validation, the policy floor and the presentation.
    let Assess (valuationDate: DateOnly, observed: Nullable<DateOnly>, price: Nullable<decimal>,
                maximumAgeDays: int, meetsConfidence) =
        let age =
            if observed.HasValue then Nullable (valuationDate.DayNumber - observed.Value.DayNumber)
            else Nullable()
        let status =
            if not price.HasValue then MarkStatus.MissingPrice
            elif price.Value <= 0m then MarkStatus.NonPositivePrice
            elif not age.HasValue then MarkStatus.Undated
            elif age.Value < 0 then MarkStatus.Future
            elif age.Value > maximumAgeDays then MarkStatus.Stale
            elif not meetsConfidence then MarkStatus.InsufficientConfidence
            else MarkStatus.Current
        { AgeDays = age; Status = status }
