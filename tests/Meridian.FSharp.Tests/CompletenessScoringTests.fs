module Meridian.FSharp.Tests.CompletenessScoringTests

open System
open Xunit
open FsCheck
open Meridian.FSharp.Calculations

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(1000).WithReplay(Some { Rnd = Rnd(20261223UL); Size = None })

let private sessionStart = TimeOnly(13, 30)
let private sessionEnd = TimeOnly(20, 0)
let private startMinute = 13 * 60 + 30
let private endMinute = 20 * 60

let private evaluate rate events minutes =
    CompletenessScoring.Evaluate(sessionStart, sessionEnd, rate, events, minutes)

[<Fact>]
let ``Score and coverage stay within bounds for any distinct minutes of the day`` () =
    let property (rate: int) (events: int) (minutes: Set<int>) (fullDay: bool) =
        let covered = if fullDay then seq { 0 .. 1439 } else minutes |> Seq.map (fun m -> abs (m % 1440)) |> Seq.distinct
        let result = evaluate (int64 (abs (rate % 10000))) (int64 (abs (events % 100000))) covered
        Assert.InRange(result.Score, 0.0, 1.0)
        Assert.InRange(result.CoveragePercent, 0.0, 100.0)
        Assert.True(result.CoveredDuration <= result.TradingDuration)
        Assert.True(result.MissingEvents >= 0L)
    Check.One(config, property)

[<Fact>]
let ``Session includes its first minute and excludes its end minute`` () =
    let covered minute = (evaluate 60L 1L [ minute ]).CoveredDuration.TotalMinutes
    Assert.Equal(0.0, covered (startMinute - 1))
    Assert.Equal(1.0, covered startMinute)
    Assert.Equal(1.0, covered (endMinute - 1))
    Assert.Equal(0.0, covered endMinute)

[<Fact>]
let ``Score blends events and coverage seventy to thirty`` () =
    let result = evaluate 60L 195L (seq { startMinute .. startMinute + 77 })
    Assert.Equal(390L, result.ExpectedEvents)
    Assert.Equal(195L, result.MissingEvents)
    Assert.Equal(20.0, result.CoveragePercent)
    Assert.Equal(0.41, result.Score)

[<Theory>]
[<InlineData(0L, 0.0)>]
[<InlineData(1L, 1.0)>]
let ``Without an expectation any event is complete`` (events: int64, expected: float) =
    Assert.Equal(expected, (evaluate 0L events []).Score)

[<Theory>]
[<InlineData(0)>]
[<InlineData(-4)>]
[<InlineData(9)>]
let ``Minute of day is read in UTC`` (offsetHours: int) =
    let instant = DateTimeOffset(2026, 2, 11, 13, 30, 0, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(float offsetHours))
    Assert.Equal(startMinute, CompletenessScoring.MinuteOfDay instant)
