module Meridian.FSharp.Tests.ScenarioTests

open System
open Xunit
open FsCheck
open Meridian.Contracts.FixedIncome
open Meridian.FSharp.Calculations
open Meridian.FSharp.Domain.MarketEvents
open Meridian.FSharp.Ledger
open Meridian.FSharp.Pricing
open Meridian.FSharp.Risk
open Meridian.FSharp.Risk.ExecutionScenarios

let private now = DateTimeOffset.UnixEpoch
let private value = function Ok x -> x | Error reason -> failwithf "%A" reason
let private property p = Check.One(Config.QuickThrowOnFailure.WithMaxTest(250),p)

[<Fact>]
let ``Backtest prices both sides with fees and never uses future or unavailable depth`` () =
    let q: QuoteEvent =
        { Symbol = "ABC"; BidPrice = 99m; AskPrice = 101m; BidSize = 100L; AskSize = 50L
          SequenceNumber = 1L; Timestamp = now; ExchangeTimestamp = None; StreamId = None }
    let policy =
        { Version = "test-v1"; Slippage = 10m<Bps>; Commission = 0.01m<Money/Units>
          MaxSpread = 200m<Bps>; Participation = 0.2m; MaxAge = TimeSpan.FromSeconds 2. }
    let fill qty = simulateFill now q.Symbol qty policy
    let buy = fill 10m<Units> q |> value
    let sell = fill -10m<Units> q |> value
    Assert.Equal(-1011.11m,decimal buy.CashChange)
    Assert.Equal(988.91m,decimal sell.CashChange)
    Assert.Equal(decimal (buy.Shortfall + sell.Shortfall),decimal (-buy.CashChange - sell.CashChange))
    Assert.True(fill 11m<Units> q |> Result.isError)
    Assert.True(fill 10m<Units> { q with Timestamp = now.AddTicks 1L } |> Result.isError)
    Assert.True(fill 10m<Units> { q with Timestamp = now.AddSeconds(-3.) } |> Result.isError)
    Assert.True(fill 10m<Units> { q with ExchangeTimestamp = Some(now.AddTicks 1L) } |> Result.isError)
    Assert.True(fill 10m<Units> { q with ExchangeTimestamp = Some(now.AddSeconds(-3.)) } |> Result.isError)
    Assert.True(fill 10m<Units> { q with ExchangeTimestamp = Some(now.AddSeconds(-2.)) } |> Result.isOk)

let private terms =
    { Kind = OptionKind.Call; Spot = 100.; Strike = 100.; Rate = 0.05; DividendYield = 0.; Volatility = 0.2; Years = 1. }

[<Fact>]
let ``European calibration recovers volatility and respects put call parity and sensitivities`` () =
    let call = BlackScholes.european terms
    let put = BlackScholes.european { terms with Kind = OptionKind.Put }
    Assert.InRange(call.Price,10.4505,10.4507)
    Assert.InRange(abs (call.Price - put.Price - 100. + 100. * exp(-0.05)),0.,1e-8)
    Assert.True(call.Gamma > 0. && call.Vega > 0. && call.Delta > 0. && put.Delta < 0.)
    let iv = BlackScholes.impliedVolatility terms.Kind call.Price 100. 100. 0.05 0. 1. 1e-9 100
    Assert.Equal(CalibrationStatus.Solved,iv.Status)
    Assert.InRange(abs (iv.Volatility.Value-0.2),0.,1e-7)
    let surface = VolatilitySurface([|90.;110.|],[|0.5;1.|],array2D [[0.2;0.2];[0.2;0.2]])
    Assert.InRange(abs (surface.Interpolate(100.,0.75)-0.2),0.,1e-12)

let private limits = { Participation = 0.1m; MaxDaysToExit = 2m; MaxSymbolWeight = 0.9m; MaxLoss = 5m }
let private shock =
    { UnderlyingReturn = -0.1m; RateMove = 100m<Bps>; SpreadMove = 50m<Bps>
      VolatilityChange = 0.; YearsElapsed = 0. }
let private holding =
    { Key = "lot1"; Symbol = "ABC"; Exposure = Equity 10m; SignedUnits = 20m
      Multiplier = 1m; DailyVolume = 100m; ExitCost = 10m<Bps> }

[<Fact>]
let ``Portfolio shock retains gross exposure and does not reuse daily liquidity between lots`` () =
    let short = { holding with Key = "lot2"; SignedUnits = -10m }
    let result = stress limits shock [|holding;short|] |> value
    Assert.Equal(300m,result.GrossExposure)
    Assert.Equal(100m,result.NetExposure)
    Assert.Equal(-10m,result.MarketChange)
    Assert.Equal(-10.27m,result.LiquidationChange)
    Assert.Equal(3m,result.Lines.[0].DaysToExit)
    Assert.Equal(3,result.Breaches.Length)
    Assert.True(stress limits shock [|holding;holding|] |> Result.isError)
    Assert.True(stress limits shock [|holding;{short with DailyVolume=1m}|] |> Result.isError)

[<Fact>]
let ``Contract stress and single holding moves agree through expiry`` () =
    let exposure = UnitExposure.Option(terms,0)
    let unitValue = HoldingScenarios.Value exposure
    let position = {holding with Exposure=EuropeanOption terms; SignedUnits= -3m; Multiplier=100m}
    let moves =
        [ 0.,0.1m,0.05,-65m
          0.5,0.1m,0.05,-65m
          terms.Years,0.1m,0.05,-65m
          0.,0m,-0.199,-500m
          0.5,0m,-0.30,-500m ]
    for elapsed,spot,volatility,rate in moves do
        let change = {shock with UnderlyingReturn=spot; VolatilityChange=volatility; RateMove=rate*1m<Bps>; YearsElapsed=elapsed}
        let move: HoldingMove =
            { PriceReturn=change.UnderlyingReturn; VolatilityChange=change.VolatilityChange
              RateBps=decimal change.RateMove; YearsLater=elapsed }
        let expected = HoldingScenarios.Change(exposure,unitValue,move) * position.SignedUnits * position.Multiplier
        let result = stress limits change [|position|] |> value
        Assert.Equal(expected,result.MarketChange)

[<Fact>]
let ``Negative volatility moves stop at one percent or the lower starting volatility`` () =
    let shock = {shock with UnderlyingReturn=0m; RateMove=0m<Bps>; VolatilityChange= -0.199}
    for starting,floor in [0.20,0.01; 0.005,0.005; 0.,0.] do
        let original = {terms with Volatility=starting; Rate=0.}
        let holding = {holding with Exposure=EuropeanOption original; SignedUnits= -3m; Multiplier=100m}
        let result = stress limits shock [|holding|] |> value
        let expected = decimal (BlackScholes.european {original with Volatility=floor}).Price * -300m
        Assert.Equal(expected,result.Lines.[0].Stressed)

[<Fact>]
let ``Yield and scenario entry points explicitly use v2 while a v1 receipt keeps its refusal`` () =
    let schedule = [|BondPricingCashFlow(100m,1m); BondPricingCashFlow(0m,2000m)|]
    let bond =
        { Flows = schedule; Yield = -0.5m; Convention = BondYieldConvention.NominalPeriodic
          PaymentsPerYear = 1; AccruedInterest = 1m }
    let priced,_,_ = BondPricingMath.TryPrice(schedule, bond.Yield, bond.Convention, bond.PaymentsPerYear)
    Assert.False(priced)
    let result = FixedIncome.Revalue(bond,100m,0m)
    let sparse = FixedIncome.Revalue({ bond with Flows = [|schedule.[0]|] },100m,0m)
    Assert.Equal(sparse, result)
    Assert.Equal(200m, result.Baseline.DirtyPrice)
    Assert.Equal(199m, result.CleanPrice)
    Assert.Equal("bond-pricing-math-v2", FixedIncome.BondPricingModelVersion)
    Assert.Equal(FixedIncome.BondPricingModelVersion, SecurityCalculations.YieldModelVersion)
    let flows = [1m,100m; 2000m,0m]
    let solved = SecurityCalculations.solveYield 200m flows 1 |> value
    Assert.InRange(abs (solved + 0.5m),0m,0.00000000001m)
    Assert.Equal(Some solved, SecurityCalculations.purchaseYield 200m flows 1)
    Assert.Equal(Some solved, SecurityCalculations.bookYield 200m flows 1)

[<Fact>]
let ``Bond duration convexity and full revaluation agree on direction`` () =
    let bond =
        { Flows = [|BondPricingCashFlow(105m,1m)|]; Yield = 0.05m
          Convention = BondYieldConvention.AnnualEffective; PaymentsPerYear = 1; AccruedInterest = 1m }
    let result = FixedIncome.Revalue(bond,100m,50m)
    Assert.Equal(99m,result.CleanPrice)
    Assert.True(result.Baseline.ModifiedDuration > 0m && result.Baseline.Convexity > 0m)
    let rows = [|{holding with Exposure=Bond bond};{holding with Key="option"; Symbol="OPT"; Exposure=EuropeanOption terms}|]
    let portfolio = stress limits shock rows |> value
    Assert.True(portfolio.MarketChange < 0m)
    Assert.True(stress limits {shock with YearsElapsed=2.} rows |> Result.isError)

[<Fact>]
let ``Marks reconcile FX income and price and incomplete FX prevents fund distribution`` () =
    let position =
        { Key="lot"; Currency="EUR"; Quantity=10m; Multiplier=1m; LocalBasis=100m; FunctionalBasis=110m
          ApprovedPrice=Nullable 12m; FxRateToBase=Nullable 1.2m; LocalAccruedInterest=5m }
    let evaluate pos = PortfolioValuation.Evaluate("USD",100m,20m,0m,[|pos|])
    let policy: FundReview.FeePolicy =
        { CurrencyDecimals=2; AnnualManagementRate=0.01m; PerformanceRate=0.2m
          DayCount=365; YearBasis=365; HighWaterMark=200m; HurdleAmount=0m }
    let tiers: WaterfallRules.Tier array = [|{Cap=Nullable();Weights=[|0.6m;0.4m|]}|]
    let nav = evaluate position
    Assert.Equal(230m,nav.NetAssetValue.Value)
    Assert.Equal(24m,nav.Positions.[0].PriceGain)
    Assert.Equal(10m,nav.Positions.[0].CurrencyGain)
    let fees = FundReview.project policy nav tiers |> value
    Assert.Equal(222.16m,fees.ClosingNav)
    Assert.Equal(22.16m,fees.Allocations |> Array.sumBy _.Amount)
    let missing = evaluate {position with FxRateToBase=Nullable()}
    Assert.False(missing.NetAssetValue.HasValue)
    Assert.True(FundReview.project policy missing tiers |> Result.isError)

[<Fact>]
let ``Brinson attribution reconciles to active return`` () =
    let segments: FundReview.Segment array =
        [| { Key="A"; Weight=0.6m; BenchmarkWeight=0.3m; Return=0.1m; BenchmarkReturn=0.08m }
           { Key="B"; Weight=0.4m; BenchmarkWeight=0.7m; Return=0.02m; BenchmarkReturn=0.04m } |]
    let rows = FundReview.attribute segments
    Assert.Equal(rows |> Array.sumBy (fun r -> r.Portfolio-r.Benchmark),
                 rows |> Array.sumBy (fun r -> r.Allocation+r.Selection+r.Interaction))

[<Fact>]
let ``Corporate actions and repeated ledger marks conserve value`` () =
    property (fun (n:int16) (p:uint16) (r:byte) ->
        let qty,price,ratio = decimal n,decimal p,decimal r + 1m
        let split = CorporateActions.Split(qty,price,Nullable(),ratio)
        let market = qty * price
        let repeat = PortfolioValuation.Changes(market,market / 2m,market)
        abs (split.Quantity*split.UnitBasis-market) < 0.000000001m && repeat.CarryingAdjustment = 0m)
    let consideration = FundReview.merger 20m 0.5m 2m 10m
    Assert.Equal(140m,consideration.MarketValue)
    let bar = CorporateActions.AdjustBar(100m,104m,98m,102m,100L,2m,CorporateActions.DividendFactor(Nullable 100m,2m).Value)
    Assert.Equal(49m,bar.Open)
    Assert.Equal(200L,bar.Volume)

[<Fact>]
let ``Generated journals conserve signed cash and refuse duplicate or unbalanced legs`` () =
    let id = Guid.Parse("c68dd3d2-761b-43dc-bf1e-f3a37ca8f117")
    let line key debit credit : LedgerLineInput =
        { EntryId=key; JournalEntryId=id; Timestamp=now; AccountName="cash"; AccountType=0
          Symbol="USD"; FinancialAccountId="test"; Debit=debit; Credit=credit; Description="test"; FunctionalCurrency="USD" }
    let validate lines = JournalValidation.validate id now "test" lines Set.empty Set.empty
    property (fun (a:uint16) (b:uint16) ->
        let x,y = (decimal a + 1m)/100m,(decimal b + 1m)/100m
        let first = line (Guid.Parse("9d12c783-987e-4bdd-8992-08abef57da39")) x 0m
        let second = line (Guid.Parse("f49b6851-51b8-4766-9a32-5a0d35881b02")) y 0m
        let offset = line (Guid.Parse("83729852-6a26-44a2-b41b-b864c941ece5")) 0m (x+y)
        let dr,cr,balanced = validate [first;second;offset]
        let _,_,unbalanced = validate [first;second;{offset with Credit=offset.Credit+0.01m}]
        let _,_,duplicate = validate [first;{second with EntryId=first.EntryId};offset]
        dr = cr && balanced.IsEmpty && not unbalanced.IsEmpty && not duplicate.IsEmpty)

[<Fact>]
let ``Larger shocks cannot pass a breached linear equity loss limit`` () =
    property (fun (a:byte) (b:byte) ->
        let assess n =
            let result = stress limits {shock with UnderlyingReturn = -decimal n / 255m} [|holding|] |> value
            Array.contains "Loss" result.Breaches
        not (assess (min a b)) || assess (max a b))
