module Meridian.FSharp.Tests.PriceSelectionTests

open System
open System.Text.Json
open Xunit
open FsCheck
open Meridian.Contracts.SecurityMaster
open Meridian.FSharp.Pricing.PriceSelection

let private at = DateTimeOffset.Parse "2026-05-03T12:00:00Z"
let private security = Guid.Parse "50518a5c-a4ed-435a-a4c2-b9f494b5e45a"
let private currency = SecurityPriceUnit.CurrencyPerUnit
let private price id value days = SecurityRawPriceDto(id,value,at.AddDays(-days),currency)
let private policy =
    let entries = [| for i,s in [3,"C";2,"B";1,"A";4,"D"] -> PricingHierarchyEntryDto(i,s,s,1) |]
    SecurityPricingHierarchyDto(security,null,entries,at.AddMonths(-1),"test")

let private select rows = evaluate security null "USD" policy rows at AdvisoryTolerancePercent

[<Fact>]
let ``Hierarchy outranks consensus and outlier never modifies source prices`` () =
    let rows = [price "a" 150m 0.; price "B" 101m 0.; price "C" 100m 0.; price "D" 100m 0.; price "E" 3m 0.]
    let result = select rows
    Assert.Equal(150m, result.Selected.Price)
    Assert.Equal(100.5m, result.Evidence.MedianPrice.Value)
    Assert.Equal(4, result.Evidence.ComparableCount)
    Assert.Equal(RequiresReview, result.Decision)
    Assert.True(result.Evidence.Sources.[0].IsOutlier)
    Assert.Equal("OutsideHierarchy",result.Evidence.Sources.[4].Reason)
    Assert.Equal(4, result.Comparisons.Length)

[<Fact>]
let ``Conflicting latest ties exclude a source without reviving a superseded price`` () =
    let rows = [price "A" 90m 1.; price "a" 91m 0.; price " A " 92m 0.; price "B" 100m 0.]
    let result = select rows
    Assert.Equal("B", result.Selected.SourceId)
    Assert.Empty(result.Comparisons)
    Assert.Equal("ConflictingObservations",result.Evidence.Sources.[0].Reason)
    Assert.Equal(JsonSerializer.Serialize result.Evidence, JsonSerializer.Serialize (select (List.rev rows)).Evidence)

[<Fact>]
let ``Freshness uses elapsed days and first stale fallback only when necessary`` () =
    let result = select [price "A" 10m 2.;price "B" 10m 1.99;price "C" 10m 0.]
    Assert.Equal("B",result.Selected.SourceId)
    Assert.Equal(1,result.AgeDays)
    Assert.Equal(2,result.Evidence.ComparableCount)
    Assert.Equal("Moderate",result.Evidence.Confidence)
    let stale = select [price "A" 90m 10.;price "B" 91m 2.]
    Assert.True(stale.IsStale)
    Assert.Equal("A",stale.Selected.SourceId)
    Assert.False(stale.Evidence.MedianPrice.HasValue)
    Assert.Equal(RequiresReview,stale.Decision)

[<Fact>]
let ``Comparisons retain exact values even across basis mismatches or percentage overflow`` () =
    let diffUnit = SecurityRawPriceDto("C",99m,at,SecurityPriceUnit.PercentOfPar)
    let result = select [price "A" 0.01m 0.;price "B" Decimal.MaxValue 0.;diffUnit]
    Assert.Equal(2,result.Comparisons.Length)
    Assert.True(result.Comparisons |> Array.forall (fun c -> not c.PctDiffFromGoldenCopy.HasValue))
    Assert.Equal(2,result.Evidence.ComparableCount)
    Assert.Equal("Incomparable",result.Evidence.Sources.[2].Reason)
    let extreme = select [price "A" Decimal.MaxValue 0.;price "B" Decimal.MaxValue 0.]
    Assert.Equal(Decimal.MaxValue,extreme.Evidence.MedianPrice.Value)
    let zero = select [price "A" 0m 0.;price "B" 10m 0.]
    Assert.Equal(RequiresReview,zero.Decision)
    Assert.False(zero.Comparisons.[0].PctDiffFromGoldenCopy.HasValue)

[<Fact>]
let ``Empty missing invalid and future observations cannot establish a mark`` () =
    Assert.Equal(Unavailable, (select []).Decision)
    Assert.Null((select [price "A" 1m -1.]).Selected)
    let invalid = SecurityRawPriceDto("A",99m,at,SecurityPriceUnit.Unspecified)
    Assert.Equal(Rejected,(select [invalid]).Decision)
    Assert.Null((select [price "outside" 10m 0.]).Selected)

[<Fact>]
let ``Selection matches an independent hierarchy scan and ignores input permutations and future prices`` () =
    let property (a:int16) (b:int16) (c:int16) =
        let make id x = price id (1m + abs (decimal x)) (float (abs (int x) % 4))
        let rows = [make "A" a;make "B" b;make "C" c]
        let expected = rows |> List.tryFind (fun r -> (at-r.PriceAsOf).Days <= 1) |> Option.defaultValue rows.Head
        let result = select rows
        let shuffled = select (price "A" 300m -1. :: List.rev rows)
        result.Selected = expected && result.Selected = shuffled.Selected &&
        JsonSerializer.Serialize result.Evidence = JsonSerializer.Serialize shuffled.Evidence
    Check.One(Config.QuickThrowOnFailure.WithMaxTest(500),property)

[<Fact>]
let ``Repeated source entries cannot inflate independent confidence`` () =
    let entries = [|PricingHierarchyEntryDto(1,"A","A",1);PricingHierarchyEntryDto(2," a ","A",1)|]
    let invalid = SecurityPricingHierarchyDto(security,null,entries,at,"test")
    let result = evaluate security null "USD" invalid [price "A" 10m 0.] at 1m
    Assert.Null(result.Selected)
    Assert.Equal(0,result.Evidence.ComparableCount)

[<Fact>]
let ``Sufficient independent positive evidence passes while a stale mark cannot authorize risk`` () =
    let accepted = select [price "A" 100m 0.;price "B" 101m 0.;price "C" 99m 0.]
    Assert.Equal(Accepted,accepted.Decision)
    Assert.Equal("High",accepted.Evidence.Confidence)
    let stale = select [price "A" 100m 2.]
    match Meridian.FSharp.Risk.ExecutionScenarios.assessReference stale with
    | Meridian.FSharp.Risk.RiskTypes.Reject _ -> ()
    | _ -> failwith "Stale risk reference was not rejected"

[<Fact>]
let ``Currency and quotation differences do not corroborate a selected price`` () =
    let basis = SecurityPriceQuotationEvidence(SecurityPriceBasis.Clean,SecurityQuotationConvention.CurrencyPerUnit,
                                               SecurityQuoteStatus.Mid,DateOnly(2026,5,5),"T+2")
    let foreign = SecurityRawPriceDto("B",100m,at,currency,QuoteCurrency="EUR")
    let quoted = SecurityRawPriceDto("C",100m,at,currency,Quotation=basis)
    let result = select [price "A" 100m 0.;foreign;quoted]
    Assert.Equal(1,result.Evidence.ComparableCount)
    Assert.True(result.Comparisons |> Array.forall (fun c -> not c.PctDiffFromGoldenCopy.HasValue))
    let tie = SecurityRawPriceDto("B",100m,at,currency,QuoteCurrency="USD")
    let replay rows = JsonSerializer.Serialize (select rows).Evidence
    Assert.Equal(replay [foreign;tie],replay [tie;foreign])

[<Fact>]
let ``Equal same-time prices replay the same decimal precision regardless of arrival order`` () =
    let rows = [price "A" 100m 0.;price "A" 100.000m 0.]
    let result = select rows
    Assert.Equal(3uy,result.Selected.Price.Scale)
    Assert.Equal(JsonSerializer.Serialize result.Evidence,JsonSerializer.Serialize (select (List.rev rows)).Evidence)
