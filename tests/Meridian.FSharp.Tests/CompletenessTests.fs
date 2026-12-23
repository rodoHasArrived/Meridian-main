module Meridian.FSharp.Tests.CompletenessTests

open System
open Xunit
open FsCheck.Xunit
open Meridian.FSharp.Calculations

let private sessionStart = TimeOnly(13, 30)
let private sessionEnd = TimeOnly(20, 0)

let private evaluate events rate minutes =
    CompletenessRules.Evaluate(
        { EventCount = events; ExpectedEventsPerHour = rate; CoveredMinutes = ResizeArray<int>(minutes: seq<int>) },
        sessionStart,
        sessionEnd)

[<Fact>]
let ``Session includes its start minute and excludes its end minute`` () =
    Assert.Equal(TimeSpan.FromMinutes 1.0, (evaluate 1L 100L [ 810 ]).CoveredDuration)
    Assert.Equal(TimeSpan.FromMinutes 1.0, (evaluate 1L 100L [ 1199 ]).CoveredDuration)
    Assert.Equal(TimeSpan.Zero, (evaluate 2L 100L [ 809; 1200 ]).CoveredDuration)

[<Fact>]
let ``Every minute of the day scores exactly one`` () =
    let result = evaluate 650L 100L [ 0 .. 1439 ]
    Assert.Equal(1.0, result.Score)
    Assert.Equal(100.0, result.CoveragePercent)
    Assert.Equal(result.TradingDuration, result.CoveredDuration)
    Assert.Equal(0L, result.MissingEvents)

[<Fact>]
let ``Event count weighs seventy percent and coverage thirty`` () =
    Assert.Equal(0.7, (evaluate 650L 100L []).Score)
    Assert.Equal(0.3, (evaluate 0L 100L [ 810 .. 1199 ]).Score)

[<Fact>]
let ``Zero expectation scores on presence alone`` () =
    Assert.Equal(1.0, (evaluate 1L 0L []).Score)
    Assert.Equal(0.0, (evaluate 0L 0L []).Score)

[<Property>]
let ``Score and coverage stay bounded for any minutes`` (events: int) (rate: int) (minutes: int list) =
    let minutes = minutes |> List.map (fun m -> int (abs (int64 m) % 1440L)) |> List.distinct
    let result = evaluate (abs (int64 events)) (abs (int64 rate)) minutes
    result.Score >= 0.0 && result.Score <= 1.0
    && result.CoveragePercent >= 0.0 && result.CoveragePercent <= 100.0

[<Property>]
let ``Minute of day ignores the timestamp offset`` (minute: int) (offsetMinutes: int) =
    let minute = int (abs (int64 minute) % 1440L)
    let offset = TimeSpan.FromMinutes(float (int64 offsetMinutes % 841L))
    let instant = DateTimeOffset(2026, 2, 11, 0, 0, 0, TimeSpan.Zero).AddMinutes(float minute)
    CompletenessRules.UtcMinuteOfDay(instant.ToOffset offset) = minute

[<Fact>]
let ``Calibration waits for both the window and the minimum events`` () =
    let calibrate (minutes: float) events =
        CompletenessRules.TryCalibrate(TimeSpan.FromMinutes minutes, events, 60, 10)
    Assert.False((calibrate 59.0 100L).HasValue)
    Assert.False((calibrate 60.0 9L).HasValue)
    Assert.Equal(Nullable 10L, calibrate 60.0 10L)
    Assert.Equal(Nullable 5L, calibrate 120.0 10L)
    Assert.Equal(Nullable 1L, calibrate 6000.0 10L)
