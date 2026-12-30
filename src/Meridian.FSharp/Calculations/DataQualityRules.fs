namespace Meridian.FSharp.Calculations

open System

[<Struct; RequireQualifiedAccess>]
type SequenceClassification =
    | Accepted
    | Duplicate
    | Reset
    | OutOfOrder
    | Gap

/// The tracker applies the cursor and history changes under its stream lock.
[<Struct>]
type SequenceDecision =
    { Classification: SequenceClassification
      NextSequence: int64
      ExpectedSequence: int64
      GapSize: int64 }

[<Struct; RequireQualifiedAccess>]
type GapSeverityBand =
    | Minor
    | Moderate
    | Significant
    | Major
    | Critical

[<RequireQualifiedAccess>]
module DataQualityRules =
    /// Sequence numbers are nonnegative. The initial cursor is -1, so after
    /// initialization the distance in either direction always fits in int64.
    [<CompiledName("ClassifySequence")>]
    let classifySequence (last: int64) (current: int64) seen (gapThreshold: int64) (resetThreshold: int64) =
        let expected = if last = Int64.MaxValue then last else last + 1L
        let inline decision classification next size =
            { Classification = classification
              NextSequence = next
              ExpectedSequence = expected
              GapSize = size }

        if last = -1L then
            decision SequenceClassification.Accepted current 0L
        elif seen then
            decision SequenceClassification.Duplicate last 0L
        elif current < last then
            let distance = last - current
            if distance > resetThreshold then
                decision SequenceClassification.Reset current distance
            else
                decision SequenceClassification.OutOfOrder last distance
        elif current - last > gapThreshold then
            decision SequenceClassification.Gap current (current - last - 1L)
        else
            decision SequenceClassification.Accepted current 0L

    [<CompiledName("ClassifyGapSeverity")>]
    let classifyGapSeverity (duration: TimeSpan) (thresholdSeconds: int) =
        let seconds = duration.TotalSeconds
        let threshold = float thresholdSeconds
        if seconds < threshold then GapSeverityBand.Minor
        elif seconds < threshold * 5.0 then GapSeverityBand.Moderate
        elif seconds < threshold * 30.0 then GapSeverityBand.Significant
        elif seconds < threshold * 60.0 then GapSeverityBand.Major
        else GapSeverityBand.Critical
