module Meridian.FSharp.Tests.TradeAccountingProperties

open Xunit
open FsCheck
open Meridian.FSharp.Ledger

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(500).WithReplay(Some { Rnd = Rnd(20261220UL); Size = None })

[<Fact>]
let ``Fractional fills preserve signed position and fees under both allocation policies`` () =
    let property (held: int) (trade: int) (cents: int) =
        let position = decimal held / 1000m
        let execution = (if trade = 0 then 1m else decimal trade) / 1000m
        let commission = abs (decimal cents) / 100m
        let split policy = TradeAccounting.AllocateFill(position, execution, commission, policy)
        let simulated = split CommissionAllocation.Proportional
        let paper = split CommissionAllocation.ClosingLegFirst
        for allocation in [simulated; paper] do
            let afterRelief = position - allocation.CloseLong + allocation.CoverShort
            Assert.Equal(position + execution, afterRelief + allocation.OpenLong - allocation.OpenShort)
            Assert.Equal(abs execution, allocation.ClosingQuantity + abs allocation.SignedOpening)
            Assert.Equal(commission, allocation.ClosingCommission + allocation.OpeningCommission)
            Assert.InRange(allocation.ClosingQuantity, 0m, abs position)
            Assert.InRange(allocation.ClosingCommission, 0m, commission)
            Assert.True(afterRelief = 0m || allocation.SignedOpening = 0m || sign afterRelief = sign allocation.SignedOpening)
            Assert.Equal(position * (position + execution) < 0m, allocation.IsReversal)
        Assert.Equal(simulated.SignedOpening, paper.SignedOpening)
        Assert.Equal(simulated.ClosingQuantity, paper.ClosingQuantity)
        Assert.Equal((if paper.ClosingQuantity > 0m then commission else 0m), paper.ClosingCommission)
        Assert.Equal(commission * simulated.ClosingQuantity / abs execution, simulated.ClosingCommission)
        true
    Check.One(config, property)

[<Fact>]
let ``Final lot relief exhausts basis and mirrored long and short profits cancel`` () =
    let property (basisCents: int) (priceCents: int) (units: int) (first: int) =
        let basis = abs (decimal basisCents) / 100m
        let quantity = 2m + abs (decimal units)
        let tranche = 1m + abs (decimal first) % (quantity - 1m)
        let part = TradeAccounting.AllocateSlice(basis, tranche, quantity)
        let final = TradeAccounting.AllocateSlice(basis - part, quantity - tranche, quantity - tranche)
        let price = abs (decimal priceCents) / 100m
        let pnl short count value = TradeAccounting.RealizedPnl(short, count * price, value)
        Assert.Equal(basis, part + final)
        Assert.Equal(0m, pnl true quantity basis + pnl false quantity basis)
        Assert.Equal(pnl false quantity basis, pnl false tranche part + pnl false (quantity - tranche) final)
        true
    Check.One(config, property)
