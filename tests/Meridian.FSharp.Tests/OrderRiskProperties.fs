module Meridian.FSharp.Tests.OrderRiskProperties

open System
open Xunit
open FsCheck
open Meridian.Execution.Sdk
open Meridian.FSharp.Interop
open Meridian.FSharp.Risk

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(500).WithReplay(Some { Rnd = Rnd(20261222UL); Size = None })

let private order side kind quantity limit stop =
    OrderRequest(Symbol = "AAPL", Type = kind, Side = side, Quantity = quantity,
                 LimitPrice = limit, StopPrice = stop)

[<Fact>]
let ``Only a buy limit can cap outright valuation below the market`` () =
    let property (quote: int) (floor: int) (units: int) =
        let market = (1m + abs (decimal quote)) / 100m
        let stated = (1m + abs (decimal floor)) / 100m
        let quantity = (1m + abs (decimal units)) / 10m
        let value request price = OrderValuation.Measure(request, OrderValuation.Classify request, price, 0m)
        let limit side = order side OrderType.Limit quantity (Nullable stated) (Nullable())
        let stop side = order side OrderType.StopMarket quantity (Nullable()) (Nullable stated)
        Assert.Equal(Nullable (quantity * stated), value (limit OrderSide.Buy) (Nullable market))
        Assert.Equal(Nullable (quantity * stated), value (limit OrderSide.Buy) (Nullable()))
        for request in [limit OrderSide.Sell; stop OrderSide.Buy; stop OrderSide.Sell] do
            Assert.Equal(Nullable (quantity * max market stated), value request (Nullable market))
            Assert.Equal(Nullable<decimal>(), value request (Nullable()))
        true
    Check.One(config, property)

[<Fact>]
let ``Projected gross conserves offsetting lots and exposure outside the traded name`` () =
    let property (longValue: int) (shortValue: int) (outside: int) (trade: int) =
        let longBook, shortBook = abs (decimal longValue), abs (decimal shortValue)
        let other, delta = abs (decimal outside), decimal trade
        let side = if delta < 0m then OrderSide.Sell else OrderSide.Buy
        let request = order side OrderType.Market (abs delta) (Nullable()) (Nullable())
        let gross, net = longBook + shortBook, longBook - shortBook
        let context signed =
            RiskInterop.CreatePortfolioContext(request, Nullable (gross + other), Nullable gross, Nullable net,
                Nullable 10000m, Nullable (abs delta), signed, Nullable(), Nullable(), Nullable(), Nullable())
        let signed = context (OrderValuation.Signed(request, Nullable (abs delta)))
        let hedged = 2m * min longBook shortBook
        Assert.Equal(hedged + abs (net + delta), RiskRules.projectedSymbolAbsoluteExposure signed)
        Assert.Equal(Nullable (other + hedged + abs (net + delta)), RiskInterop.ProjectGrossExposure signed)
        Assert.Equal(Nullable (gross + other + abs delta), RiskInterop.ProjectGrossExposure (context (Nullable())))
        true
    Check.One(config, property)

[<Fact>]
let ``Stop and limit bands are mirror images including saturated evidence`` () =
    let property (priceTicks: int) (markTicks: int) (band: int) =
        let price = (1m + abs (decimal priceTicks)) / 100m
        let mark = (1m + abs (decimal markTicks)) / 100m
        let maximum = 1m + abs (decimal band)
        let deviation result =
            match result with
            | RiskRules.PriceBand.Within -> None
            | RiskRules.PriceBand.Breach (amount, _) -> Some amount
        for tested, reference in [price, mark; Decimal.MaxValue, 0.1m] do
            let limit = RiskRules.limitBand "AAPL" OrderSide.Buy tested reference maximum
            let stop = RiskRules.triggerBand "AAPL" OrderSide.Sell tested reference maximum
            let evidence = RiskInterop.AggressiveDeviationPercent(OrderSide.Buy, Nullable tested, Nullable reference)
            Assert.Equal(deviation limit, deviation stop)
            Assert.Equal((if evidence.Value > maximum then Some evidence.Value else None), deviation limit)
        true
    Check.One(config, property)
