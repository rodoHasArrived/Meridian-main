module Meridian.FSharp.Tests.FillPricingProperties

open System
open Xunit
open FsCheck
open Meridian.Execution.Sdk
open Meridian.FSharp.Trading

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(1000).WithReplay(Some { Rnd = Rnd(20261224UL); Size = None })

let private positive (n: int) = 1m + abs (decimal n)

[<Fact>]
let ``Replay checks both raw and rounded prices against the limit in both directions`` () =
    let property (priceUnits: int) (tickUnits: int) (offset: int) =
        let raw = positive priceUnits / 100m
        let tick = positive tickUnits / 100m
        let limit = raw + decimal (offset % 5) / 100m
        let nearest = Decimal.Round(raw / tick, MidpointRounding.ToEven) * tick
        for buy in [true; false] do
            let inside p = if buy then p <= limit else p >= limit
            let valid = limit > 0m && nearest > 0m && inside raw && inside nearest
            let bound = PriceConstraint.Limit limit
            let decision = FillPricing.Replay(buy, bound, raw, tick)
            Assert.Equal(valid, decision.ExecutablePrice.HasValue)
            if valid then
                let actual = decision.ExecutablePrice.Value
                Assert.Equal(nearest, actual)
                Assert.Equal(0m, actual % tick)
                Assert.Equal<FillPriceDecision>(decision, FillPricing.Replay(buy, bound, actual, tick))
        true
    Check.One(config, property)

[<Fact>]
let ``Only an admitted paper observation can survive a rejected tick adjustment`` () =
    let property (n: int) (step: int) (margin: int) =
        let price = positive n / 100m
        let tick = positive step / 100m
        let delta = abs (decimal margin) / 1000m
        let low, high = price - delta, price + delta
        let rounded = Decimal.Round(price / tick, MidpointRounding.AwayFromZero) * tick
        for buy in [true; false] do
            let decide raw =
                FillPricing.Paper(buy, PriceConstraint.Limit price, raw, tick, Nullable low, Nullable high)
            let safe = rounded > 0m && rounded >= low && rounded <= high &&
                       (if buy then rounded <= price else rounded >= price)
            let actual = (decide price).ExecutablePrice
            Assert.Equal(Nullable (if safe then rounded else price), actual)
            Assert.False((decide (if buy then price + 0.01m else price - 0.01m)).ExecutablePrice.HasValue)
        true
    Check.One(config, property)

[<Fact>]
let ``Decimal extremes either align exactly or return a reason without wrapping`` () =
    let replay = fun p t -> FillPricing.Replay(true, PriceConstraint.Market, p, t)
    Assert.Equal(Nullable Decimal.MaxValue, (replay Decimal.MaxValue 0.0000000000000000000000000001m).ExecutablePrice)
    Assert.Equal<FillPriceDecision>(FillPriceDecision.Rejected PricingIssue.Unrepresentable, replay Decimal.MaxValue 2m)
    Assert.Equal<FillPriceDecision>(FillPriceDecision.Rejected PricingIssue.NonPositive, replay 0.01m 1m)
    Assert.Equal<FillPriceDecision>(FillPriceDecision.Rejected PricingIssue.InvalidBound,
        FillPricing.Replay(true, PriceConstraint.Limit 0m, 100m, 0m))
    Assert.Equal<FillPriceDecision>(FillPriceDecision.Retained(100.03m, PricingIssue.LimitViolation),
        FillPricing.Paper(true, PriceConstraint.Limit 100.03m, 100.03m, 0.05m, Nullable 99m, Nullable 101m))
    Assert.Equal<FillPriceDecision>(FillPriceDecision.Retained(100.03m, PricingIssue.OutsideObservation),
        FillPricing.Paper(true, PriceConstraint.Market, 100.03m, 0.05m, Nullable 100m, Nullable 100.04m))

[<Fact>]
let ``A rounded decimal product cannot add a share to an exact participation limit`` () =
    let below, at, above = 1.9999999999999999999999999999m, 2m, 2.0000000000000000000000000001m
    for volume, capacity in [ below, 0L; at, 1L; above, 1L ] do
        Assert.Equal(capacity, FillLiquidity.ParticipationCapacity(volume, 0.5m))
        Assert.Equal(capacity, FillLiquidity.BarQuantityExact(1L, volume, 1L, 0.5m, true))
    let tiny = FillLiquidity.PlanImpactExact(10L, 0.0000000000000000000000000001m, 0.1m, 4)
    Assert.Equal(4, tiny.Slices)
    Assert.Equal(0.5m, tiny.Fraction)

[<Fact>]
let ``Fractional volume affects participation and impact before whole share conversion`` () =
    Assert.Equal(1L, FillLiquidity.BarQuantityExact(3L, 1.75m, 3L, 0.6m, true))
    Assert.Equal(0L, FillLiquidity.BarQuantityExact(3L, 1.75m, 3L, 0.6m, false))
    Assert.Equal(0L, FillLiquidity.BarQuantityExact(1L, 0.75m, 1L, 0m, true))
    Assert.Equal(Int64.MaxValue, FillLiquidity.ParticipationCapacity(Decimal.MaxValue, 1m))
    let plan = FillLiquidity.PlanImpactExact(1L, 6.25m, 0.1m, 10)
    Assert.Equal(0.04m, plan.Fraction)
    Assert.Equal(2, plan.Slices)

[<Fact>]
let ``Participation and sliced impact conserve available quantity and worsen monotonically`` () =
    let property (requested: int) (liquidity: int) (available: int) (slices: int) =
        let requested, volume = int64 (positive requested), int64 (positive liquidity)
        let budget = int64 (positive available)
        let qty = FillLiquidity.BarQuantity(requested, volume, budget, 0.5m, true)
        Assert.Equal(min (volume / 2L) (min requested budget), qty)
        let all = FillLiquidity.BarQuantity(requested, volume, budget, 0.5m, false)
        Assert.Equal((if qty = requested then qty else 0L), all)
        let plan = FillLiquidity.PlanImpact(qty, volume, 2m, 1 + abs (slices % 20))
        let mutable total = 0L
        let mutable previousBuy, previousSell = 100m, 100m
        for i = 0 to plan.Slices - 1 do
            total <- total + plan.QuantityAt(i)
            let price buy = plan.PriceAt(i, buy, 100m, PriceConstraint.Market, 0.05m).ExecutablePrice.Value
            let buy, sell = price true, price false
            Assert.InRange(buy, previousBuy, 150m)
            Assert.InRange(sell, 50m, previousSell)
            previousBuy <- buy
            previousSell <- sell
        Assert.Equal(qty, total)
        true
    Check.One(config, property)

[<Fact>]
let ``Pricing for exposure covers the execution touch and the supplied midpoint`` () =
    let property (bid: int) (ask: int) (mid: int) =
        let b, a, m = positive bid, positive ask, positive mid
        for side, touch in [OrderSide.Buy, a; OrderSide.Sell, b] do
            let mark = PriceSelection.RiskQuote(Nullable side, b, a, Nullable m)
            Assert.Equal(Nullable (max touch m), mark.Price)
            let execution = PriceSelection.Touch(side, Nullable b, Nullable a, Nullable(), Nullable())
            Assert.Equal(Nullable touch, execution.Price)
            Assert.Equal((if m > touch then PriceOrigin.Midpoint else execution.Origin), mark.Origin)
        true
    Check.One(config, property)

[<Fact>]
let ``Tick age is symmetric and cannot overflow near either end of the clock`` () =
    let property (time: int) (tolerance: int) =
        let ticks = int64 (positive tolerance)
        let offset = int64 time
        let at = DateTimeOffset.UnixEpoch
        let stamp = at.AddTicks(offset)
        let window = TimeSpan.FromTicks(ticks)
        let assessment = PriceFreshness.Assess(Nullable stamp, Nullable(), at, Nullable window)
        Assert.Equal((abs offset <= ticks), assessment.UseQuote)
        Assert.Equal((not assessment.UseQuote), assessment.Stalled)
        Assert.Equal(PriceFreshness.IsCurrent(stamp, at, window), assessment.UseQuote)
        true
    Check.One(config, property)
    for at in [DateTimeOffset.MinValue; DateTimeOffset.MaxValue] do
        Assert.True(PriceFreshness.IsCurrent(at, at, TimeSpan.MaxValue))
    Assert.False(PriceFreshness.IsCurrent(DateTimeOffset.MinValue, DateTimeOffset.MaxValue, TimeSpan.FromDays(1.)))

[<Fact>]
let ``Spread is separate from charges and multipliers affect only principal based costs`` () =
    let property (count: int) (factor: int) =
        let qty, multiplier = positive count, positive factor
        let costs = TransactionCosts.Paper(-qty, 100m, Nullable 99m, multiplier,
                                          CommissionRate.PerUnit 1m, 0m, Nullable(), 2m, 100m, 200m)
        Assert.Equal(qty, costs.Commission)
        Assert.Equal(2m + qty * multiplier, costs.Fees)
        Assert.Equal(2m * qty * multiplier, costs.SlippageCost)
        Assert.Equal(qty * multiplier, costs.SpreadCost)
        true
    Check.One(config, property)

[<Fact>]
let ``Replay schedules retain precision and paper schedules round only the final amounts`` () =
    let property (count: int) (amount: int) (points: int) =
        let quantity, price, rate = int64 count, positive amount / 100m, positive points / 100m
        let size = abs (decimal quantity)
        let replay schedule = TransactionCosts.ReplayCommission(quantity, price, schedule, 1m, 10m)
        let bounded raw = min 10m (max 1m raw)
        Assert.Equal(bounded (size * rate), replay (CommissionRate.PerUnit rate))
        Assert.Equal(bounded (size * price * (rate / 10000m)), replay (CommissionRate.BasisPoints rate))
        let costs = TransactionCosts.Paper(decimal quantity, price, Nullable(), 1m,
                                          CommissionRate.PerUnit rate, 1m, Nullable 10m, 0m, 0m, 0m)
        let expected = if quantity = 0L then 0m else Decimal.Round(bounded (size * rate), 2, MidpointRounding.AwayFromZero)
        Assert.Equal(expected, costs.Commission)
        true
    Check.One(config, property)
    let free = CommissionRate.PerUnit 0m
    Assert.Equal(1m, TransactionCosts.ReplayCommission(10L, 100m, free, 1m, 10m))
    Assert.Equal(0m, TransactionCosts.Paper(10m, 100m, Nullable(), 1m, free, 1m, Nullable(), 0m, 0m, 0m).Commission)

[<Fact>]
let ``Price-only selection and diagnostic selection agree for every input combination`` () =
    let options = [Nullable(); Nullable -1m; Nullable 0m; Nullable 101m; Nullable 102m]
    for bid in options do
        for ask in options do
            for last in options do
                for close in options do
                    let prices = { Bid = bid; Ask = ask; LastTrade = last; BarLow = Nullable(); BarHigh = Nullable(); BarClose = close }
                    for side in [OrderSide.Buy; OrderSide.Sell; enum<OrderSide> 99] do
                        let first = List.tryFind (fun (p: Nullable<decimal>) -> p.GetValueOrDefault() > 0m) >> Option.defaultValue (Nullable())
                        let quote = if side = OrderSide.Buy then ask else bid
                        let expected fields = if PriceSelection.ValidSide side then first fields else Nullable()
                        Assert.Equal(expected [quote;last;close], prices.Touch side)
                        Assert.Equal(expected [last;close;quote], prices.Trigger side)
                        Assert.Equal(prices.Touch side, (prices.SelectTouch side).Price)
                        Assert.Equal(prices.Trigger side, (prices.SelectTrigger side).Price)
    let mark = PriceSelection.RiskQuote(Nullable(), 100m, 101m, Nullable())
    Assert.Equal(SelectionReason.MissingMidpoint, mark.Reason)
    Assert.Equal(PriceOrigin.Ask, mark.Origin)

[<Fact>]
let ``A representable midpoint survives an overflowing sum and unsafe adjustments cannot improve a fill`` () =
    let large = Decimal.MaxValue
    let prices = { Bid = Nullable large; Ask = Nullable large; LastTrade = Nullable(); BarLow = Nullable(); BarHigh = Nullable(); BarClose = Nullable() }
    Assert.Equal(Nullable large, prices.MidPrice)
    let struct (_, midpoint) = FillRules.EvaluateBar(FillOrderKind.Market, true, false, true,
                                                   Nullable(), Nullable(), large, large, large, large)
    Assert.Equal(Nullable large, midpoint)
    for buy in [true;false] do
        let invalid = FillPricing.ApplySlippage(buy, 100m, -1m, 101m, 99m, 50m)
        Assert.Equal<FillPriceDecision>(FillPriceDecision.Rejected PricingIssue.InvalidSlippage, invalid)
    Assert.Equal<FillPriceDecision>(FillPriceDecision.Rejected PricingIssue.Unrepresentable,
        FillPricing.Replay(true, PriceConstraint.Market, large, 0.4m))

[<Fact>]
let ``Disabled basis point charges preserve flat fees and reported spread precision`` () =
    for rate in [0m; -1m] do
        for multiplier in [1m; 1.00m] do
            let costs = TransactionCosts.Paper(2m, 100m, Nullable 99m, multiplier,
                                              CommissionRate.BasisPoints rate, 1m, Nullable(), 0.125m, rate, rate)
            Assert.Equal(0m, costs.Commission)
            Assert.Equal(0.13m, costs.Fees)
            Assert.Equal(0m, costs.SlippageCost)
            Assert.Equal(2m, costs.SpreadCost)
            Assert.Equal(multiplier.Scale, costs.SpreadCost.Scale)

[<Fact>]
let ``Representable charges survive overflowing unscaled intermediates`` () =
    let costs = TransactionCosts.Paper(100m, Decimal.MaxValue, Nullable(), 0.01m,
                                      CommissionRate.BasisPoints 10000m, 0m, Nullable(), 0m, 100m, 10m)
    Assert.Equal(Decimal.MaxValue, costs.Commission)
    Assert.Equal(Decimal.MaxValue * 0.01m, costs.Fees)
    Assert.Equal(Decimal.Round(Decimal.MaxValue * 0.001m, 2, MidpointRounding.AwayFromZero), costs.SlippageCost)

[<Fact>]
let ``Half ticks preserve the distinct replay and paper conventions`` () =
    let bound = PriceConstraint.Market
    let replay = FillPricing.Replay(true, bound, 100.025m, 0.05m)
    let paper = FillPricing.Paper(true, bound, 100.025m, 0.05m, Nullable 100m, Nullable 101m)
    Assert.Equal<FillPriceDecision>(FillPriceDecision.Accepted 100m, replay)
    Assert.Equal<FillPriceDecision>(FillPriceDecision.Accepted 100.05m, paper)

[<Fact>]
let ``Queue priority reserves whole units without manufacturing liquidity`` () =
    let property (n: int) (fraction: int) =
        let size = positive n + 0.99m
        let queue = abs (decimal (fraction % 101)) / 100m
        let available = FillLiquidity.VisibleQuantity(size, queue)
        Assert.Equal(int64 (Decimal.Floor(Decimal.Floor(size) * (1m - queue))), available)
        true
    Check.One(config, property)
    Assert.Equal(0L, FillLiquidity.VisibleQuantity(-1m, 0m))
    Assert.Equal(Int64.MaxValue, FillLiquidity.VisibleQuantity(Decimal.MaxValue, 0m))

[<Fact>]
let ``Replay rounding never crosses a newly triggered stop or rescues an untriggered order`` () =
    let property (cents: uint16) (increment: byte) (offset: int16) =
        let price = 1m + decimal cents / 100m
        let tick = (1m + decimal (increment % 50uy)) / 100m
        let stop = price + decimal (offset % 51s) / 100m
        let below = Decimal.Floor(price / tick) * tick
        let above = Decimal.Ceiling(price / tick) * tick
        let nearest = Decimal.Round(price / tick, MidpointRounding.ToEven) * tick
        for buy in [true; false] do
            let triggered p = if buy then p >= stop else p <= stop
            let actual = FillPricing.Replay(buy, PriceConstraint.Stop stop, price, tick)
            if triggered price then
                let admissible = if triggered nearest then nearest elif buy then above else below
                Assert.Equal(FillPriceDecision.Accepted admissible, actual)
                Assert.Equal(0m, actual.ExecutablePrice.Value % tick)
            else
                Assert.Equal(FillPriceDecision.Rejected PricingIssue.StopViolation, actual)
        true
    Check.One(config, property)

[<Fact>]
let ``Flat slippage is symmetric before rounding and never gives the aggressor a better price`` () =
    let property (units: uint16) (bps: uint16) =
        let price = 1m + decimal units / 100m
        let rate = decimal (bps % 10000us)
        let fill buy = FillPricing.ApplySlippage(buy, price, rate, price, price, 0m).ExecutablePrice.Value
        let buy, sell = fill true, fill false
        buy - price = price - sell && buy >= price && sell <= price &&
        buy - sell = 2m * price * rate / 10000m
    Check.One(config, property)
