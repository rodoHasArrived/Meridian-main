namespace Meridian.FSharp.Calculations

open System
open System.Collections.Generic

/// Observed activity for one symbol and UTC date.
[<Struct>]
type CompletenessObservation =
    { EventCount: int64
      ExpectedEventsPerHour: int64
      /// Distinct UTC minutes of the day (0-1439) holding at least one event.
      CoveredMinutes: IReadOnlyCollection<int> }

/// Completeness score and its parts; score and coverage percentage are rounded.
[<Struct>]
type CompletenessResult =
    { Score: float
      ExpectedEvents: int64
      MissingEvents: int64
      TradingDuration: TimeSpan
      CoveredDuration: TimeSpan
      CoveragePercent: float }

/// Pure completeness rules. State, locking, timers and logging stay with the C# caller.
[<AbstractClass; Sealed>]
type CompletenessRules private () =

    static let eventWeight = 0.7
    static let coverageWeight = 0.3

    static let minuteOf (time: TimeOnly) = time.Hour * 60 + time.Minute

    /// UTC minute of the day, whatever offset the timestamp carries.
    static member UtcMinuteOfDay(timestamp: DateTimeOffset) =
        let utc = timestamp.UtcDateTime
        utc.Hour * 60 + utc.Minute

    /// Expected hourly rate learned from the calibration window, or null while the
    /// window is too short or holds too few events.
    static member TryCalibrate(elapsed: TimeSpan, eventCount: int64, windowMinutes: int, minEvents: int) : Nullable<int64> =
        if elapsed.TotalMinutes >= float windowMinutes && eventCount >= int64 minEvents then
            Nullable(max 1L (int64 (float eventCount / elapsed.TotalHours)))
        else
            Nullable()

    /// Score activity against a UTC session that includes its start minute and
    /// excludes its end minute, so a full session covers exactly 100%.
    static member Evaluate(observation: CompletenessObservation, sessionStart: TimeOnly, sessionEnd: TimeOnly) =
        let tradingDuration = sessionEnd - sessionStart
        let tradingMinutes = int tradingDuration.TotalMinutes
        let expectedEvents = int64 (tradingDuration.TotalHours * float observation.ExpectedEventsPerHour)

        let first, last = minuteOf sessionStart, minuteOf sessionEnd
        let covered =
            observation.CoveredMinutes
            |> Seq.filter (fun minute -> minute >= first && minute < last)
            |> Seq.length

        let coveragePercent =
            if tradingMinutes > 0 then float covered / float tradingMinutes * 100.0 else 0.0

        let score =
            if expectedEvents = 0L then
                if observation.EventCount > 0L then 1.0 else 0.0
            else
                let eventScore = min 1.0 (float observation.EventCount / float expectedEvents)
                eventScore * eventWeight + coveragePercent / 100.0 * coverageWeight

        { Score = Math.Round(score, 4)
          ExpectedEvents = expectedEvents
          MissingEvents = max 0L (expectedEvents - observation.EventCount)
          TradingDuration = tradingDuration
          CoveredDuration = TimeSpan.FromMinutes(float covered)
          CoveragePercent = Math.Round(coveragePercent, 2) }
