module Meridian.FSharp.Tests.MarketStatisticsTests

open System
open System.Collections.Generic
open Xunit
open FsCheck
open Meridian.Execution.Sdk
open Meridian.FSharp.Trading

[<Fact>]
let ``Paper prices distinguish touches and triggers across every subset of inputs`` () =
    for mask = 0 to 63 do
        let observed bit price = if mask &&& bit <> 0 then Nullable price else Nullable()
        let prices =
            { Bid = observed 1 97m; Ask = observed 2 103m; LastTrade = observed 4 101m
              BarLow = observed 8 94m; BarHigh = observed 16 108m; BarClose = observed 32 99m }
        let present values = List.choose Option.ofNullable values
        let trades = present [prices.LastTrade; prices.BarClose]
        let quotes = present [prices.Bid; prices.Ask]
        let low = quotes @ trades @ present [prices.BarLow]
        let high = quotes @ trades @ present [prices.BarHigh]
        let bound f values = if List.isEmpty values then Nullable() else Nullable (f values)
        Assert.Equal((mask <> 0), prices.HasAnyObservation)
        Assert.Equal(bound List.min low, prices.EnvelopeLow)
        Assert.Equal(bound List.max high, prices.EnvelopeHigh)
        for side, quote in [OrderSide.Buy, prices.Ask; OrderSide.Sell, prices.Bid] do
            let first values = values |> List.tryHead |> Option.toNullable
            let touch = first (present [quote] @ trades)
            Assert.Equal(touch, prices.Touch side)
            Assert.Equal(first (trades @ present [quote]), prices.Trigger side)
            let struct (result, triggered) =
                PaperMatching.Evaluate(side, OrderType.Market, Nullable(), Nullable(), false, prices)
            Assert.False(triggered)
            match result, Option.ofNullable touch with
            | PaperExecution.Fill price, Some expected ->
                Assert.Equal(expected, price)
                Assert.InRange(price, prices.EnvelopeLow.Value, prices.EnvelopeHigh.Value)
            | PaperExecution.NoMarketData, None -> ()
            | _ -> failwithf "Unexpected paper match for mask %d, side %A" mask side

[<Fact>]
let ``Triggered paper limits use the executable quote even outside a stale bar range`` () =
    let prices =
        { Bid = Nullable 90m; Ask = Nullable 110m; LastTrade = Nullable 100m
          BarLow = Nullable 98m; BarHigh = Nullable 102m; BarClose = Nullable 99m }
    for side, limit in [OrderSide.Buy, 110m; OrderSide.Sell, 90m] do
        for alreadyTriggered in [true; false] do
            let struct (result, triggered) =
                PaperMatching.Evaluate(side, OrderType.StopLimit, Nullable limit, Nullable 100m, alreadyTriggered, prices)
            Assert.True(triggered)
            Assert.Equal<PaperExecution>(PaperExecution.Fill limit, result)
            Assert.Equal(limit, prices.Clamp limit)

[<Fact>]
let ``Drawdown follows the first deepest percentage loss and its own recovery`` () =
    let check path expected =
        Assert.Equal<Drawdown>(expected, PerformanceStatistics.MaxDrawdown(100m, path))
    check [50m; 100m; 400m; 300m; 400m]
          { Amount = 100m; Fraction = 0.5m; TroughIndex = 0; RecoveryIndex = 1 }
    check [80m; 100m; 200m; 120m; 180m]
          { Amount = 80m; Fraction = 0.4m; TroughIndex = 3; RecoveryIndex = -1 }
    check [80m; 100m; 80m; 101m]
          { Amount = 20m; Fraction = 0.2m; TroughIndex = 0; RecoveryIndex = 1 }
    check [] { Amount = 0m; Fraction = 0m; TroughIndex = -1; RecoveryIndex = -1 }

[<Fact>]
let ``One pass drawdown equals the independent high water marks at every sample`` () =
    let property (start: int) (values: int array) =
        let initial = decimal start
        let equity = values |> Array.map decimal
        let observations =
            equity |> Array.mapi (fun i value ->
                let high = Array.fold max initial equity[0..i]
                let fraction = if high > 0m then (high - value) / high else 0m
                high, high - value, fraction)
        let actual = PerformanceStatistics.MaxDrawdown(initial, equity)
        let amount = observations |> Array.fold (fun best (_, loss, _) -> max best loss) 0m
        let fraction = observations |> Array.fold (fun best (_, _, loss) -> max best loss) 0m
        let trough = observations |> Array.tryFindIndex (fun (_, _, loss) -> loss > 0m && loss = fraction)
        let recovery =
            trough |> Option.bind (fun i ->
                let high, _, _ = observations[i]
                equity |> Array.indexed |> Array.tryFindIndex (fun (j, price) -> j > i && price >= high))
        Assert.Equal(amount, actual.Amount)
        Assert.Equal(fraction, actual.Fraction)
        Assert.Equal(Option.defaultValue -1 trough, actual.TroughIndex)
        Assert.Equal(Option.defaultValue -1 recovery, actual.RecoveryIndex)
        true
    let config = Config.QuickThrowOnFailure.WithMaxTest(500).WithReplay(Some { Rnd = Rnd(20261223UL); Size = None })
    Check.One(config, property)

[<Fact>]
let ``Risk ratios respect dated rates, sample volatility and the no-loss convention`` () =
    let start = DateOnly(2026, 1, 1)
    let rates = Dictionary<DateOnly, float>()
    rates[start] <- 0.073
    let ratios returns =
        let periods = returns |> Array.mapi (fun index value -> struct (start.AddDays index, value))
        PerformanceStatistics.RiskAdjustedReturns(periods, 0.0365, rates)
    let struct (sharpe, sortino) = ratios [|0.0102; -0.0199; 0.0301|]
    let mean = 0.02 / 3.0
    let squares = [0.01; -0.02; 0.03] |> List.sumBy (fun x -> (x - mean) * (x - mean))
    Assert.Equal(mean / sqrt (squares / 2.0) * sqrt 365.0, sharpe, 10)
    Assert.Equal(mean / 0.02 * sqrt 365.0, sortino, 10)
    let struct (flat, noLoss) = ratios [|0.0102; 0.0101|]
    Assert.Equal(0.0, flat)
    Assert.True(Double.IsPositiveInfinity noLoss)
    let struct (earlySharpe, earlySortino) = ratios [|0.2|]
    Assert.Equal(0.0, earlySharpe)
    Assert.Equal(0.0, earlySortino)
