module Meridian.FSharp.Tests.WaterfallAndAmortizationTests

open System
open Xunit
open FsCheck
open Meridian.FSharp.Ledger

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(300).WithReplay(Some { Rnd = Rnd(415UL); Size = None })

let private tier cap weights : WaterfallRules.Tier = { Cap = cap; Weights = weights }

[<Fact>]
let ``Rounding up exhausts a capped tier before the last investor`` () =
    let tiers =
        [| tier (Nullable 0.02m) [| 0.25m; 0.25m; 0.25m; 0.25m |]
           tier (Nullable()) [| 0.5m; 0.5m |] |]
    let rows = WaterfallRules.Allocate(0.035m, tiers, 2)
    let actual = rows |> Array.map (fun r -> r.TierIndex, r.RuleIndex, r.Amount)
    Assert.Equal<(int * int * decimal) array>(
        [| 0, 0, 0.01m; 0, 1, 0.01m; 1, 0, 0.01m; 1, 1, 0.005m |], actual)

[<Fact>]
let ``Capped tiers may leave profit undistributed`` () =
    let tiers = [| tier (Nullable 3m) [| 1m |]; tier (Nullable 5m) [| 1m |] |]
    let rows = WaterfallRules.Allocate(10m, tiers, 2)
    Assert.Equal(8m, rows |> Array.sumBy (fun r -> r.Amount))

[<Fact>]
let ``A retained catch-up pool takes priority over the rounded GP estimate`` () =
    let prior : WaterfallRules.PriorDistribution =
        { Capital = 100m; Preferred = 12m; GpCatchUp = 1.01m; CatchUpPool = 2.01m }
    let split p = WaterfallRules.Distribute(100m, 12m, 10m, 0.2m, 0.5m, p, 2)
    let exact = split prior
    let estimated = split { prior with CatchUpPool = 0m }
    Assert.Equal(5.99m, exact.GpCatchUp + exact.LpCatchUp)
    Assert.Equal(5.98m, estimated.GpCatchUp + estimated.LpCatchUp)
    Assert.Equal(3m, exact.GpCatchUp)

[<Fact>]
let ``Distributions preserve capital and preferred priority and conserve cash`` () =
    let property (a: uint16) (b: uint16) (c: uint16) (scale: byte) (rate: byte) =
        let prior : WaterfallRules.PriorDistribution =
            { Capital = 10m; Preferred = 5m; GpCatchUp = 0m; CatchUpPool = 0m }
        let capital, preferred, cash = decimal a / 100m, decimal b / 100m, decimal c / 10m
        let carry = decimal (rate % 99uy) / 100m
        let catchUp = if rate % 2uy = 0uy then carry else (1m + carry) / 2m
        let split = WaterfallRules.Distribute(capital, preferred, cash, carry, catchUp, prior, int scale % 5)
        let paid = min cash (max 0m (capital - prior.Capital))
        let amounts =
            [ split.ReturnOfCapital; split.PreferredReturn; split.LpCatchUp
              split.GpCatchUp; split.LpCarry; split.GpCarry ]
        split.ReturnOfCapital = paid
        && split.PreferredReturn = min (cash - paid) (max 0m (preferred - prior.Preferred))
        && (carry <> catchUp || (split.GpCatchUp = 0m && split.LpCatchUp = 0m))
        && List.forall (fun value -> value >= 0m) amounts
        && List.sum amounts = cash
    Check.One(config, property)

[<Fact>]
let ``Rounded period movements telescope for both discounts and premiums`` () =
    let property (a: int16) (b: int16) (c: int16) =
        let first, middle, last = decimal a / 1000m, decimal b / 1000m, decimal c / 1000m
        let round value = Decimal.Round(value, 2, MidpointRounding.AwayFromZero)
        let p = FixedIncomeAmortization.Period(middle, round first)
        let q = FixedIncomeAmortization.Period(last, p.Target)
        let movement = FixedIncomeAmortization.Split(q.SignedPremium)
        p.SignedPremium + q.SignedPremium = round last - round first
        && FixedIncomeAmortization.WindowAmount(last, middle) = q.SignedPremium
        && movement.DiscountAccretion = max 0m (-q.SignedPremium)
        && movement.PremiumAmortization = max 0m q.SignedPremium
    Check.One(config, property)

[<Fact>]
let ``Journal preserves unrounded gross components and debit credit order`` () =
    let lines = FixedIncomeAmortization.JournalLines("receivable", "income", "carrying", 1.001m, 2m, 3m)
    Assert.Equal<struct (string * decimal * decimal) array>(
        [| struct ("receivable", 1.001m, 0m); struct ("income", 0m, 1.001m)
           struct ("carrying", 2m, 0m); struct ("income", 0m, 2m)
           struct ("income", 3m, 0m); struct ("carrying", 0m, 3m) |], lines)
