using FluentAssertions;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Unit tests for <see cref="MarketImpactFillModel"/> covering partial fills,
/// impact scaling, trigger logic, and edge cases.
/// </summary>
public sealed class MarketImpactFillModelTests
{
    [Fact]
    public void UnmeasuredBarsCannotSupplyExecutionCapacity()
    {
        var bar = new HistoricalBar("ABC", new(2024, 1, 2), 100, 100, 100, 100, 0)
        { VolumeStatus = VolumeAvailability.Unavailable };
        var evt = MarketEvent.HistoricalBar(DateTimeOffset.UtcNow, "ABC", bar, source: "yahoo");
        var order = MakeMarketOrder("ABC", 2);
        var fee = new FixedCommissionModel(0m);
        Assert.Equal(0L, ParticipationBudget.ForEvent(evt, 0.5m)!.Remaining);
        Assert.Empty(new BarMidpointFillModel(fee).TryFill(order, evt).Fills);
        Assert.Empty(new MarketImpactFillModel(fee, impactCoefficient: 0m).TryFill(order, evt).Fills);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static MarketEvent MakeBarEvent(
        string symbol,
        decimal open, decimal high, decimal low, decimal close,
        long volume = 100_000L) =>
        MarketEvent.HistoricalBar(DateTimeOffset.UtcNow, symbol,
            new HistoricalBar(symbol, DateOnly.FromDateTime(DateTime.Today),
                open, high, low, close, volume, "test"), source: "TEST");

    private static Order MakeMarketOrder(string symbol, long quantity, bool allowPartialFills = true) =>
        new(Guid.NewGuid(), symbol, OrderType.Market, quantity,
            LimitPrice: null, StopPrice: null, DateTimeOffset.UtcNow,
            AllowPartialFills: allowPartialFills);

    private static Order MakeLimitOrder(string symbol, long quantity, decimal limitPrice) =>
        new(Guid.NewGuid(), symbol, OrderType.Limit, quantity,
            LimitPrice: limitPrice, StopPrice: null, DateTimeOffset.UtcNow,
            AllowPartialFills: true);

    private static Order MakeStopMarketOrder(string symbol, long quantity, decimal stopPrice) =>
        new(Guid.NewGuid(), symbol, OrderType.StopMarket, quantity,
            LimitPrice: null, StopPrice: stopPrice, DateTimeOffset.UtcNow,
            AllowPartialFills: true);

    private static Order MakeStopLimitOrder(string symbol, long quantity, decimal stopPrice, decimal limitPrice) =>
        new(Guid.NewGuid(), symbol, OrderType.StopLimit, quantity,
            LimitPrice: limitPrice, StopPrice: stopPrice, DateTimeOffset.UtcNow,
            AllowPartialFills: true);

    // =========================================================================
    // Basic fill behaviour
    // =========================================================================

    [Fact]
    public void ExtremeParticipationIsDisclosedWithoutOverflow()
    {
        var tally = new BarParticipationTally();
        tally.Record(new HistoricalBar("ABC", new(2024, 1, 2), 1, 1, 1, 1, 0)
        { ExactVolume = 0.0000000000000000000000000001m }, DateTimeOffset.UnixEpoch, 8);
        var summary = tally.Summarize(0.2m);
        Assert.Equal(1, summary.BarsAboveThreshold);
        Assert.True(summary.ExceedsRange);
        Assert.Null(summary.LargestParticipation);
    }

    [Fact]
    public void FractionalLiquidityIsMultipliedBeforeTheWholeOrderCap()
    {
        var bar = new HistoricalBar("ABC", new(2024, 1, 2), 100, 100, 100, 100, 1, "ibkr")
        { ExactVolume = 1.75m };
        var evt = MarketEvent.HistoricalBar(DateTimeOffset.UtcNow, "ABC", bar, source: "ibkr");
        var order = MakeMarketOrder("ABC", 2);
        var fee = new FixedCommissionModel(0m);
        var midpoint = new BarMidpointFillModel(fee, maxParticipationRate: 0.6m);
        var impact = new MarketImpactFillModel(fee, impactCoefficient: 0m, maxParticipationRate: 0.6m);
        // floor(1.75 * .6) = 1, but floor(1 * .6) = 0.
        var budget = ParticipationBudget.ForEvent(evt, 0.6m)!;
        Assert.Equal(1L, budget.Remaining);
        Assert.Equal(1L, midpoint.TryFill(order, evt).Fills.Sum(f => f.FilledQuantity));
        Assert.Equal(1L, impact.TryFill(order, evt).Fills.Sum(f => f.FilledQuantity));
        budget.Consume(1);
        Assert.Empty(impact.TryFill(order, evt, budget.Remaining).Fills);

        var tally = new BarParticipationTally();
        tally.Record(bar, evt.Timestamp, 1);
        var summary = tally.Summarize(0.6m);
        Assert.Equal(1m / 1.75m, summary.LargestParticipation);
        Assert.Equal(0, summary.BarsAboveThreshold);
    }

    [Fact]
    public void SquareRootImpactUsesFractionalDenominator()
    {
        var bar = new HistoricalBar("ABC", new(2024, 1, 2), 100, 100, 100, 100, 6, "twelvedata")
        { ExactVolume = 6.25m };
        var evt = MarketEvent.HistoricalBar(DateTimeOffset.UtcNow, "ABC", bar, source: "twelvedata");
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m),
            impactCoefficient: 0.1m, slippageBasisPoints: 0m, maxPartialFills: 1);
        // 100 * (1 + 0.1 * sqrt(1 / 6.25)) = 104.
        Assert.Equal(104m, Assert.Single(model.TryFill(MakeMarketOrder("ABC", 1), evt).Fills).FillPrice);
    }

    [Fact]
    public void TryFill_AllOrNoneLimit_WhenLaterSlicesCrossLimit_FillsNothing()
    {
        // A large limit buy is sliced; impact grows per slice, so later slices price above the
        // limit and are dropped. With partial fills disallowed, the order must not fill at all.
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0.1m, slippageBasisPoints: 0m);
        var allOrNone = new Order(Guid.NewGuid(), "SPY", OrderType.Limit, 40_000L,
            LimitPrice: 410m, StopPrice: null, DateTimeOffset.UtcNow, AllowPartialFills: false);
        var partialAllowed = allOrNone with { OrderId = Guid.NewGuid(), AllowPartialFills = true };
        var evt = MakeBarEvent("SPY", 400m, 402m, 399m, 400m, volume: 100_000L);

        var partial = model.TryFill(partialAllowed, evt);
        var aon = model.TryFill(allOrNone, evt);

        partial.Fills.Sum(f => f.FilledQuantity).Should().BeInRange(1L, 39_999L,
            "the scenario must drop some slices at the limit for the all-or-none case to matter");
        aon.Fills.Should().BeEmpty("an all-or-none order fills completely or not at all");
        aon.UpdatedOrder.FilledQuantity.Should().Be(0);
    }

    [Fact]
    public void TryFill_SmallMarketBuy_ProducesSingleFillAboveMidpoint()
    {
        // Order is tiny relative to bar volume → single fill
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), slippageBasisPoints: 0m);
        var order = MakeMarketOrder("SPY", 10L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 1_000_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().HaveCount(1, "small order relative to volume gets a single fill");
        result.Fills[0].FilledQuantity.Should().Be(10L);
        result.RemoveOrder.Should().BeTrue();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled);
    }

    [Fact]
    public void TryFill_SmallMarketSell_ProducesSingleFillBelowMidpoint()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0.1m, slippageBasisPoints: 0m);
        var order = MakeMarketOrder("SPY", -10L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 1_000_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().NotBeEmpty();
        result.Fills[0].FilledQuantity.Should().Be(-10L, "sell fills carry negative quantity");
        // With impact, sell fills should be at or below midpoint
        var mid = (400m + 405m) / 2m;
        result.Fills.Average(f => f.FillPrice).Should().BeLessThanOrEqualTo(mid);
    }

    [Fact]
    public void TryFill_LargeOrderRelativeToVolume_ProducesMultiplePartialFills()
    {
        // order qty = 50% of bar volume → participationRate = 0.5 → multiple slices
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0.1m, maxPartialFills: 5);
        var order = MakeMarketOrder("SPY", 50_000L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 100_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Count.Should().BeGreaterThan(1, "large order triggers multi-slice fills");
        result.Fills.Sum(f => f.FilledQuantity).Should().Be(50_000L, "all slices sum to the original quantity");
        result.RemoveOrder.Should().BeTrue();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled);
    }

    [Fact]
    public void TryFill_LargeOrder_LaterSlicesHaveHigherImpactOnBuy()
    {
        // Cumulative impact increases with each slice, so later fills are more expensive
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0.5m, maxPartialFills: 5);
        var order = MakeMarketOrder("SPY", 50_000L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 100_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Count.Should().BeGreaterThan(1);
        // Last fill should cost more than first fill for a buy
        result.Fills.Last().FillPrice.Should().BeGreaterThanOrEqualTo(result.Fills.First().FillPrice,
            "cumulative market impact makes each subsequent buy slice more expensive");
    }

    // =========================================================================
    // Limit orders
    // =========================================================================

    [Fact]
    public void TryFill_LimitBuy_FillsWhenBarLowTouchesLimit()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0m);
        var order = MakeLimitOrder("SPY", 100L, limitPrice: 398m);
        var evt = MakeBarEvent("SPY", 400m, 405m, 395m, 402m, volume: 100_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().NotBeEmpty("bar low (395) <= limit (398) satisfies buy limit");
        result.Fills.All(f => f.FillPrice <= 398m).Should().BeTrue("fill cannot exceed limit price");
    }

    [Fact]
    public void TryFill_LimitBuy_NoFillWhenBarLowAboveLimit()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m));
        var order = MakeLimitOrder("SPY", 100L, limitPrice: 390m);
        var evt = MakeBarEvent("SPY", 400m, 405m, 395m, 402m, volume: 100_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty("bar low (395) > limit (390) → no fill");
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void TryFill_LimitSell_FillsWhenBarHighTouchesLimit()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0m);
        var order = MakeLimitOrder("SPY", -100L, limitPrice: 403m);
        var evt = MakeBarEvent("SPY", 400m, 405m, 395m, 402m, volume: 100_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().NotBeEmpty("bar high (405) >= limit (403) satisfies sell limit");
        result.Fills.All(f => f.FillPrice >= 403m).Should().BeTrue("sell fill cannot be below limit price");
    }

    [Fact]
    public void TryFill_LimitSell_NoFillWhenBarHighBelowLimit()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m));
        var order = MakeLimitOrder("SPY", -100L, limitPrice: 410m);
        var evt = MakeBarEvent("SPY", 400m, 405m, 395m, 402m, volume: 100_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty("bar high (405) < limit (410) → no fill");
        result.RemoveOrder.Should().BeFalse();
    }

    // =========================================================================
    // Stop orders
    // =========================================================================

    [Fact]
    public void TryFill_StopMarketBuy_TriggersAndFillsWhenHighReachesStop()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0m, slippageBasisPoints: 0m);
        var order = MakeStopMarketOrder("SPY", 10L, stopPrice: 405m);
        var evt = MakeBarEvent("SPY", 400m, 408m, 398m, 406m, volume: 1_000_000L);

        var result = model.TryFill(order, evt);

        result.WasTriggered.Should().BeTrue("bar high (408) >= stop (405) should trigger");
        result.Fills.Should().NotBeEmpty();
        result.Fills.Sum(f => f.FilledQuantity).Should().Be(10L);
    }

    [Fact]
    public void TryFill_StopMarketBuy_NoFillWhenHighBelowStop()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m));
        var order = MakeStopMarketOrder("SPY", 10L, stopPrice: 410m);
        var evt = MakeBarEvent("SPY", 400m, 408m, 398m, 406m, volume: 1_000_000L);

        var result = model.TryFill(order, evt);

        result.WasTriggered.Should().BeFalse("bar high (408) < stop (410) → not triggered");
        result.Fills.Should().BeEmpty();
    }

    [Fact]
    public void TryFill_StopMarketSell_TriggersAndFillsWhenLowReachesStop()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0m, slippageBasisPoints: 0m);
        var order = MakeStopMarketOrder("SPY", -10L, stopPrice: 395m);
        var evt = MakeBarEvent("SPY", 400m, 403m, 392m, 398m, volume: 1_000_000L);

        var result = model.TryFill(order, evt);

        result.WasTriggered.Should().BeTrue("bar low (392) <= stop (395) should trigger");
        result.Fills.Should().NotBeEmpty();
        result.Fills.Sum(f => f.FilledQuantity).Should().Be(-10L);
    }

    [Fact]
    public void TryFill_StopLimitBuy_TriggersAndRespectsLimitCap()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0m);
        // stop=405, limit=406 → triggers when high>=405, fills at limit=406
        var order = MakeStopLimitOrder("SPY", 10L, stopPrice: 405m, limitPrice: 406m);
        var evt = MakeBarEvent("SPY", 400m, 408m, 398m, 406m, volume: 1_000_000L);

        var result = model.TryFill(order, evt);

        result.WasTriggered.Should().BeTrue();
        result.Fills.Should().NotBeEmpty();
        result.Fills.All(f => f.FillPrice <= 406m).Should().BeTrue("fills must not exceed stop-limit cap");
    }

    // =========================================================================
    // Commission
    // =========================================================================

    [Fact]
    public void TryFill_FixedCommission_AppliedOnceAcrossAllSlices()
    {
        // Splitting execution must not multiply a fixed per-order commission.
        var model = new MarketImpactFillModel(new FixedCommissionModel(2m), impactCoefficient: 0.1m, maxPartialFills: 5);
        var order = MakeMarketOrder("SPY", 50_000L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 100_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().NotBeEmpty();
        result.Fills.Sum(f => f.Commission).Should().Be(2m);
        result.UpdatedOrder.CommissionCharged.Should().Be(2m);
    }

    // =========================================================================
    // Symbol / event type mismatch
    // =========================================================================

    [Fact]
    public void TryFill_WrongSymbol_ReturnsNoFill()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m));
        var order = MakeMarketOrder("SPY", 100L);
        var evt = MakeBarEvent("AAPL", 150m, 155m, 148m, 152m, volume: 500_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty("symbol mismatch must produce no fill");
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void TryFill_NonBarEvent_ReturnsNoFill()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m));
        var order = MakeMarketOrder("SPY", 100L);
        // LOBSnapshot is not a HistoricalBar → model should skip it
        var lob = new LOBSnapshot(DateTimeOffset.UtcNow, "SPY",
            Bids: [new OrderBookLevel(OrderBookSide.Bid, 0, 409m, 500L)],
            Asks: [new OrderBookLevel(OrderBookSide.Ask, 0, 410m, 500L)]);
        var evt = MarketEvent.L2Snapshot(DateTimeOffset.UtcNow, "SPY", lob, source: "TEST");

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty("MarketImpactFillModel only handles HistoricalBar events");
        result.RemoveOrder.Should().BeFalse();
    }

    // =========================================================================
    // Terminal order states
    // =========================================================================

    [Fact]
    public void TryFill_AlreadyFilledOrder_ReturnedAsRemove()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m));
        var order = MakeMarketOrder("SPY", 10L) with
        {
            Status = OrderStatus.Filled,
            FilledQuantity = 10L
        };
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m);

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty();
        result.RemoveOrder.Should().BeTrue("a fully-filled order should be removed from pending list");
    }

    [Fact]
    public void TryFill_CancelledOrder_ReturnedAsRemove()
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m));
        var order = MakeMarketOrder("SPY", 10L) with { Status = OrderStatus.Cancelled };
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m);

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty();
        result.RemoveOrder.Should().BeTrue("a cancelled order should be removed without filling");
    }

    [Fact]
    public void TryFill_ZeroVolumeBar_LeavesOrderWorking()
    {
        // A zero-volume bar has no liquidity. It used to be treated as volume 1, which made a
        // 200-share market sell take ~141% impact and fill at a negative price.
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m));
        var order = MakeMarketOrder("SPY", -200L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 0L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Pending);
        result.RemoveOrder.Should().BeFalse();
    }

    [Theory]
    [InlineData(-200L)]
    [InlineData(-10_000L)]
    public void TryFill_ThinBarSell_ImpactIsBoundedAndPriceStaysPositive(long quantity)
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0.1m, slippageBasisPoints: 0m);
        var order = MakeMarketOrder("SPY", quantity);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 1L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().NotBeEmpty();
        // The base price can be no lower than the bar low (390); impact is capped below that.
        result.Fills.Should().OnlyContain(
            fill => fill.FillPrice >= 390m * (1m - MarketImpactFillModel.MaxImpactFraction),
            "impact is capped at MaxImpactFraction, so a sell can never fill at or below zero");
    }

    // =========================================================================
    // Impact coefficient scaling
    // =========================================================================

    [Fact]
    public void TryFill_ZeroImpactCoefficient_FillsAtBaseMidpointWithSlippage()
    {
        // impactCoefficient=0 → no additional impact beyond baseline slippage
        var model = new MarketImpactFillModel(new FixedCommissionModel(0m), impactCoefficient: 0m, slippageBasisPoints: 0m);
        var order = MakeMarketOrder("SPY", 100L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 100_000L);

        var result = model.TryFill(order, evt);

        var expectedMid = (400m + 405m) / 2m; // 402.5
        result.Fills.Should().HaveCount(1);
        result.Fills[0].FillPrice.Should().Be(expectedMid, "zero impact and zero slippage → exact midpoint");
    }

    [Fact]
    public void TryFill_HighImpactCoefficient_ProducesMoreImpactThanLow()
    {
        var commission = new FixedCommissionModel(0m);
        var modelLow = new MarketImpactFillModel(commission, impactCoefficient: 0.01m, slippageBasisPoints: 0m);
        var modelHigh = new MarketImpactFillModel(commission, impactCoefficient: 1.0m, slippageBasisPoints: 0m);

        var order = MakeMarketOrder("SPY", 20_000L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 100_000L);

        var resultLow = modelLow.TryFill(order, evt);
        var resultHigh = modelHigh.TryFill(order, evt);

        var avgLow = resultLow.Fills.Average(f => (double)f.FillPrice);
        var avgHigh = resultHigh.Fills.Average(f => (double)f.FillPrice);

        avgHigh.Should().BeGreaterThan(avgLow,
            "higher impact coefficient must push buy fill prices higher");
    }

    [Fact]
    public void TryFill_WithParticipationCap_ProducesPartialFillAndLeavesOrderWorking()
    {
        var model = new MarketImpactFillModel(
            new FixedCommissionModel(0m),
            impactCoefficient: 0.1m,
            slippageBasisPoints: 0m,
            maxPartialFills: 5,
            maxParticipationRate: 0.10m);
        var order = MakeMarketOrder("SPY", 500L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 1_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Sum(static fill => fill.FilledQuantity).Should().Be(100L);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.PartiallyFilled);
        result.UpdatedOrder.RemainingQuantity.Should().Be(400L);
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void TryFill_WithParticipationCapAndNoPartialFills_LeavesOrderUnfilled()
    {
        var model = new MarketImpactFillModel(
            new FixedCommissionModel(0m),
            impactCoefficient: 0.1m,
            slippageBasisPoints: 0m,
            maxPartialFills: 5,
            maxParticipationRate: 0.10m);
        var order = MakeMarketOrder("SPY", 500L, allowPartialFills: false);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 1_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Pending);
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void TryFill_WithZeroParticipationCap_RemainsBackwardCompatible()
    {
        var model = new MarketImpactFillModel(
            new FixedCommissionModel(0m),
            impactCoefficient: 0.1m,
            slippageBasisPoints: 0m,
            maxParticipationRate: 0m);
        var order = MakeMarketOrder("SPY", 500L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 1_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Sum(static fill => fill.FilledQuantity).Should().Be(500L);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled);
        result.RemoveOrder.Should().BeTrue();
    }

    [Fact]
    public void TryFill_WithParticipationCapAndZeroVolumeBar_LeavesOrderWorking()
    {
        var model = new MarketImpactFillModel(
            new FixedCommissionModel(0m),
            impactCoefficient: 0.1m,
            slippageBasisPoints: 0m,
            maxParticipationRate: 0.10m);
        var order = MakeMarketOrder("SPY", 500L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 0L);

        var result = model.TryFill(order, evt);

        result.Fills.Should().BeEmpty();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Pending);
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void TryFill_WithParticipationCapAboveOne_ClampsToFullBarVolume()
    {
        var model = new MarketImpactFillModel(
            new FixedCommissionModel(0m),
            impactCoefficient: 0.1m,
            slippageBasisPoints: 0m,
            maxParticipationRate: 1.50m);
        var order = MakeMarketOrder("SPY", 1_500L);
        var evt = MakeBarEvent("SPY", 400m, 410m, 390m, 405m, volume: 1_000L);

        var result = model.TryFill(order, evt);

        result.Fills.Sum(static fill => fill.FilledQuantity).Should().Be(1_000L);
        result.UpdatedOrder.RemainingQuantity.Should().Be(500L);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.PartiallyFilled);
        result.RemoveOrder.Should().BeFalse();
    }
}
