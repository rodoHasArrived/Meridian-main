module Meridian.FSharp.Tests.ClosingMarkTests

open System
open Xunit
open FsCheck
open Meridian.FSharp.Ledger

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(1000).WithReplay(Some { Rnd = Rnd(20261225UL); Size = None })

[<Fact>]
let ``A closing mark requires a positive price and dated confident evidence within policy`` () =
    let asOf = DateOnly(2026, 12, 21)
    let assess observed price age confident = ClosingMarks.Assess(asOf, observed, price, age, confident)
    let property (offset: int) (maximum: int) (cents: int) (confident: bool) =
        let offset, maximum = offset % 60, abs (maximum % 60)
        let observed = asOf.AddDays(offset)
        let result = assess (Nullable observed) (Nullable (decimal cents / 100m)) maximum confident
        let expected = cents > 0 && offset <= 0 && -offset <= maximum && confident
        Assert.Equal(Nullable (-offset), result.AgeDays)
        Assert.Equal(expected, (result.Status = MarkStatus.Current))
        true
    Check.One(config, property)
    Assert.Equal(MarkStatus.MissingPrice, (assess (Nullable()) (Nullable()) 3 true).Status)
    Assert.Equal(MarkStatus.Undated, (assess (Nullable()) (Nullable 50m) 3 true).Status)

[<Fact>]
let ``Close comparisons use the primary denominator and inclusive unrounded tolerance`` () =
    let property (primary: int) (delta: int) (tolerance: int) =
        let price = abs (decimal primary) + 100m
        let independent = price + decimal (delta % 90)
        let threshold = (abs (decimal tolerance) + 1m) / 100m
        match ClosingMarks.Compare(price, Nullable independent, threshold) with
        | CloseComparison.Compared (_, agrees) ->
            Assert.Equal((abs (independent - price) * 100m <= threshold * price), agrees)
        | other -> failwithf "Expected comparable prices, received %A" other
        true
    Check.One(config, property)
    let check price = ClosingMarks.Compare(100m, price, 1m)
    Assert.Equal<CloseComparison>(CloseComparison.Unavailable, check (Nullable()))
    Assert.Equal<CloseComparison>(CloseComparison.Compared(1m, true), check (Nullable 99m))
    Assert.Equal<CloseComparison>(CloseComparison.Compared(1.0000001m, false), check (Nullable 101.0000001m))

[<Fact>]
let ``A tiny discrepancy at a large price is not lost before the tolerance check`` () =
    let tiny = 0.0000000000000000000000000001m
    match ClosingMarks.Compare(Decimal.MaxValue, Nullable (Decimal.MaxValue - 1m), tiny) with
    | CloseComparison.Compared (gap, agrees) ->
        Assert.True(gap > tiny)
        Assert.False(agrees)
    | _ -> failwith "The gap is representable as a percentage."
    Assert.Equal<CloseComparison>(CloseComparison.Compared(50m, true),
        ClosingMarks.Compare(40000000000000000000000000000m, Nullable 20000000000000000000000000000m, 50m))

[<Fact>]
let ``Fallback permission advances only on missing or otherwise admissible stale marks`` () =
    let asOf = DateOnly(2026, 12, 21)
    let property (ageSeed: int) (maxSeed: int) (validPrice: bool) (confidence: bool) (allowed: bool) (evidence: bool) =
        let age, maximum = ageSeed % 30, abs (maxSeed % 10)
        let observed = Nullable (asOf.AddDays(-age))
        let price = Nullable (if validPrice then 100m else 0m)
        let decision = ClosingMarks.EvaluateTier(asOf, observed, price, maximum, confidence, allowed, evidence)
        let eligible = validPrice && age >= 0 && confidence && evidence
        let expected =
            if eligible && age <= maximum then MarkTierAction.Select
            elif eligible && age > maximum && allowed then MarkTierAction.Advance
            else MarkTierAction.Block
        Assert.Equal(expected, decision.Action)
        if evidence then Assert.Equal(ClosingMarks.Assess(asOf, observed, price, maximum, confidence), decision.Assessment)
        true
    Check.One(config, property)
    let missing = ClosingMarks.EvaluateTier(asOf, Nullable(), Nullable(), 0, false, false, false)
    Assert.Equal(MarkTierAction.Advance, missing.Action)
    let undated = ClosingMarks.EvaluateTier(asOf, Nullable(), Nullable 100m, 0, true, true, true)
    Assert.Equal(MarkTierAction.Block, undated.Action)
    let unset = ClosingMarks.EvaluateTier(asOf, Nullable DateOnly.MinValue, Nullable 100m, 0, true, true, true)
    Assert.Equal(MarkStatus.Undated, unset.Assessment.Status)
    Assert.Equal(MarkTierAction.Block, unset.Action)
    Assert.Throws<ArgumentException>(fun () ->
        ClosingMarks.EvaluateTier(asOf, Nullable asOf, Nullable 100m, -1, true, true, true) |> ignore) |> ignore
