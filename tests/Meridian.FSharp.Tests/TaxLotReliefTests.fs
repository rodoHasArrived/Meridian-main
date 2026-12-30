module Meridian.FSharp.Tests.TaxLotReliefTests

open System
open FsCheck
open global.Xunit
open Meridian.FSharp.Ledger

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(300).WithReplay(Some { Rnd = Rnd(713UL); Size = None })

let private slice quantity cost : ReliefSlice =
    { Quantity = quantity; UnitCost = cost; ExactBasis = Nullable() }

[<Fact>]
let ``Unversioned replay keeps the historical penny even when current allocation succeeds`` () =
    let slices = [| slice 1m 0m; slice 1m 0.005m |]
    let proceeds pricing =
        let parcels = TaxLotRelief.Price(slices, pricing, 2)
        TaxLotRelief.AllocateProceeds(parcels, pricing, 0.005m, 0.01m, 2)
    Assert.Equal<decimal array>([| 0.01m; 0m |], proceeds ReliefPricing.LegacyDiscrete)
    Assert.Equal<decimal array>([| 0m; 0.01m |], proceeds ReliefPricing.Discrete)

[<Fact>]
let ``A fully booked pool retains fractional basis while a partial pool rounds once`` () =
    let exact = { slice 1m 10m with ExactBasis = Nullable 10.004m }
    let pricing = ReliefPricing.AverageCost 10.004m
    let bases second =
        TaxLotRelief.Price([| exact; second |], pricing, 2) |> Array.map (fun p -> p.CostBasis)
    Assert.Equal<decimal array>([| 10.004m; 10.004m |], bases exact)
    Assert.Equal<decimal array>([| 10m; 10.01m |], bases (slice 1m 10m))

[<Fact>]
let ``Pooled relief conserves rounded basis and proceeds without opposing parcel signs`` () =
    let property (a: byte) (b: byte) (c: byte) (cost: uint16) (price: uint16) (scale: byte) =
        let decimals = int scale % 4
        let unitCost = decimal cost / 1000m
        let salePrice = decimal price / 1000m
        let slices = [| a; b; c |] |> Array.map (fun n -> slice ((decimal n + 1m) / 10m) unitCost)
        let quantity = slices |> Array.sumBy (fun s -> s.Quantity)
        let rounded value = Decimal.Round(value, decimals, MidpointRounding.AwayFromZero)
        let basis, proceeds = rounded (quantity * unitCost), rounded (quantity * salePrice)
        let pricing = ReliefPricing.AverageCost unitCost
        let parcels = TaxLotRelief.Price(slices, pricing, decimals)
        let amounts = TaxLotRelief.AllocateProceeds(parcels, pricing, salePrice, proceeds, decimals)
        Array.sumBy (fun p -> p.CostBasis) parcels = basis
        && Array.sum amounts = proceeds
        && Array.forall2 (fun parcel amount ->
            amount >= 0m && (amount = parcel.CostBasis || sign (amount - parcel.CostBasis) = sign (proceeds - basis))) parcels amounts
    Check.One(config, property)

[<Fact>]
let ``Discrete relief reserves break-even basis and preserves gain and loss signs`` () =
    let property (a: byte) (b: byte) (c: byte) (price: uint16) (scale: byte) (reverse: bool) =
        let decimals = int scale % 4
        let salePrice = 2m + decimal price / 1000m
        let units n = 1m + decimal n / 10m
        let slices =
            [| slice (units a) (salePrice - 2m)
               slice (units b) salePrice
               slice (units c) (salePrice + 2m) |]
        if reverse then Array.Reverse slices
        let quantity = slices |> Array.sumBy (fun s -> s.Quantity)
        let total = Decimal.Round(quantity * salePrice, decimals, MidpointRounding.AwayFromZero)
        let parcels = TaxLotRelief.Price(slices, ReliefPricing.Discrete, decimals)
        let amounts = TaxLotRelief.AllocateProceeds(parcels, ReliefPricing.Discrete, salePrice, total, decimals)
        Array.sum amounts = total
        && Array.forall2 (fun parcel amount ->
            amount >= 0m && sign (amount - parcel.CostBasis) = sign (salePrice - parcel.UnitCost)) parcels amounts
    Check.One(config, property)

let private loss quantity amount : LossParcel =
    { Quantity = quantity; Loss = amount; SecurityId = Nullable() }

let private capacity quantity : ReplacementCapacity =
    { Quantity = quantity; SecurityId = Nullable() }

[<Fact>]
let ``A zero-cent match consumes capacity before the next loss`` () =
    let result = WashSaleMatching.Allocate([| loss 1m 0.004m; loss 1m 10m |], [| capacity 1m |], 2)
    Assert.Equal(0m, result.DisallowedLoss)
    Assert.Equal(1m, result.MatchedQuantity)
    let source = Assert.Single(result.ByReplacement[0])
    Assert.Equal(0, source.SourceIndex)
    Assert.Equal(1m, source.Quantity)
    Assert.Equal(0m, source.Amount)

[<Fact>]
let ``Deferred contributions conserve loss and never reuse replacement capacity`` () =
    let property (a: byte) (b: byte) (x: byte) (y: byte) (scale: byte) =
        let units n = (decimal n + 1m) / 10m
        let losses = [| loss (units a) 1.005m; loss (units b) 4.321m |]
        let replacements = [| capacity (units x); capacity (units y) |]
        let decimals = int scale % 4
        let result = WashSaleMatching.Allocate(losses, replacements, decimals)
        let all = Array.concat result.ByReplacement
        let quantity (matches: LossContribution array) = matches |> Array.sumBy (fun m -> m.Quantity)
        let amount (matches: LossContribution array) = matches |> Array.sumBy (fun m -> m.Amount)
        result.MatchedQuantity = min (units a + units b) (units x + units y)
        && quantity all = result.MatchedQuantity
        && amount all = result.DisallowedLoss
        && Array.forall (fun (m: LossContribution) -> m.Amount >= 0m) all
        && Array.forall2 (fun (r: ReplacementCapacity) matches -> quantity matches <= r.Quantity) replacements result.ByReplacement
        && (losses |> Array.mapi (fun i parcel ->
            let matches = all |> Array.filter (fun m -> m.SourceIndex = i)
            let share = parcel.Loss * (quantity matches / parcel.Quantity)
            let expected = min parcel.Loss (Decimal.Round(share, decimals, MidpointRounding.AwayFromZero))
            quantity matches <= parcel.Quantity && amount matches = expected) |> Array.forall id)
    Check.One(config, property)
