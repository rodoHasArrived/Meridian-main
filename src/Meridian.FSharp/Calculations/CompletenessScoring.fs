namespace Meridian.FSharp.Calculations

open System

/// Completeness of one symbol's data over one trading session.
[<Struct>]
type CompletenessResult =
    { Score: float
      ExpectedEvents: int64
      MissingEvents: int64
      TradingDuration: TimeSpan
      CoveredDuration: TimeSpan
      CoveragePercent: float }

/// Pure scoring rules. Event state, locking, calibration and the clock belong to the caller.
[<RequireQualifiedAccess>]
module CompletenessScoring =
    let private eventWeight = 0.7
    let private coverageWeight = 0.3

    /// The session is configured in UTC, so the minute an instant covers must be read in UTC
    /// as well, whatever offset the timestamp carries.
    let MinuteOfDay (timestamp: DateTimeOffset) =
        let utc = timestamp.UtcDateTime
        utc.Hour * 60 + utc.Minute

    /// Blends event-count completeness with time coverage. The session is half-open: the end
    /// minute is outside it, so a session of N minutes has at most N covered minutes.
    /// Covered minutes must be distinct minutes of the UTC day.
    let Evaluate
        (sessionStart: TimeOnly, sessionEnd: TimeOnly, expectedEventsPerHour: int64, actualEvents: int64,
         coveredMinutes: seq<int>) =
        let startMinute = sessionStart.Hour * 60 + sessionStart.Minute
        let endMinute = sessionEnd.Hour * 60 + sessionEnd.Minute
        let duration = sessionEnd - sessionStart
        let sessionMinutes = int duration.TotalMinutes
        let expected = int64 (duration.TotalHours * float expectedEventsPerHour)

        let mutable covered = 0
        for minute in coveredMinutes do
            if minute >= startMinute && minute < endMinute then
                covered <- covered + 1

        let coverage = if sessionMinutes > 0 then float covered / float sessionMinutes else 0.0
        let score =
            if expected = 0L then
                if actualEvents > 0L then 1.0 else 0.0
            else
                let eventScore = min 1.0 (float actualEvents / float expected)
                eventScore * eventWeight + coverage * coverageWeight

        { Score = Math.Round(score, 4)
          ExpectedEvents = expected
          MissingEvents = max 0L (expected - actualEvents)
          TradingDuration = duration
          CoveredDuration = TimeSpan.FromMinutes(float covered)
          CoveragePercent = Math.Round(coverage * 100.0, 2) }
