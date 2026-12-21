using FluentAssertions;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Portfolio;
using Meridian.Contracts.Domain.Enums;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Pins the order-book fill model's time-in-force, stop-trigger and tick-rounding outcomes, and
/// that tick rounding is the same on the bar model. Expected values are read off the book below
/// by hand:
///
///   asks  100.00 × 50, 100.10 × 50        bids  99.90 × 50, 99.80 × 50
/// </summary>
public sealed class OrderBookFillRulesCharacterizationTests
{
    private static readonly DateTimeOffset At = new(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);

    private static MarketEvent Book(decimal firstAsk = 100.00m) =>
        MarketEvent.L2Snapshot(At, "SPY", new LOBSnapshot(
            At,
            "SPY",
            Bids:
            [
                new OrderBookLevel(OrderBookSide.Bid, 0, 99.90m, 50),
                new OrderBookLevel(OrderBookSide.Bid, 1, 99.80m, 50)
            ],
            Asks:
            [
                new OrderBookLevel(OrderBookSide.Ask, 0, firstAsk, 50),
                new OrderBookLevel(OrderBookSide.Ask, 1, firstAsk + 0.10m, 50)
            ]), source: "TEST");

    private static OrderBookFillModel Model(IReadOnlyDictionary<string, decimal>? tickSizes = null) =>
        new(new FixedCommissionModel(0m), tickSizes);

    private static Order NewOrder(
        OrderType type, long quantity, decimal? limit = null, decimal? stop = null,
        TimeInForce tif = TimeInForce.Day, bool allowPartialFills = true) =>
        new(Guid.NewGuid(), "SPY", type, quantity, limit, stop, At, TimeInForce: tif, AllowPartialFills: allowPartialFills);

    [Theory]
    [InlineData(TimeInForce.ImmediateOrCancel)]
    [InlineData(TimeInForce.FillOrKill)]
    public void ImmediateOrder_WithNothingExecutable_IsCancelledAndRemoved(TimeInForce tif)
    {
        // Buy limit 99.95 is below the best ask of 100.00, so no level is executable.
        var result = Model().TryFill(NewOrder(OrderType.Limit, 100, limit: 99.95m, tif: tif), Book());

        result.Fills.Should().BeEmpty();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Cancelled);
        result.RemoveOrder.Should().BeTrue();
    }

    [Theory]
    [InlineData(TimeInForce.Day)]
    [InlineData(TimeInForce.GoodTilCancelled)]
    public void RestingOrder_WithNothingExecutable_StaysWorking(TimeInForce tif)
    {
        var result = Model().TryFill(NewOrder(OrderType.Limit, 100, limit: 99.95m, tif: tif), Book());

        result.Fills.Should().BeEmpty();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Pending);
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void Replay_UsesTheGridAtEachEvent_ForBothFillModels()
    {
        var id = Guid.NewGuid();
        var history = new ReplayTickHistory();
        Meridian.Contracts.SecurityMaster.TradingParametersDto Row(DateTimeOffset at, decimal? tick)
            => new(id, 1m, tick, null, null, null, null, at);
        history.Add("spy", id, [Row(At, 0.02m), Row(At.AddMinutes(1), 0.05m), Row(At.AddMinutes(2), null)]);
        var book = new OrderBookFillModel(new FixedCommissionModel(0m)) { TickHistory = history };
        var bars = new BarMidpointFillModel(new FixedCommissionModel(0m), 0m) { TickHistory = history };
        const decimal raw = 100.03m;
        // Query out of order so a cached latest grid cannot pass.
        foreach (var (when, price) in new[]
        {
            (At.AddMinutes(1), 100.05m), (At.AddMinutes(1).AddTicks(-1), 100.04m),
            (At.AddMinutes(2), raw), (At.AddTicks(-1), raw), (At, 100.04m)
        })
        {
            var order = NewOrder(OrderType.Market, 10);
            var snapshot = Book(raw) with { Timestamp = when };
            var bar = MarketEvent.HistoricalBar(when, "SPY",
                new HistoricalBar("SPY", new DateOnly(2024, 1, 2), raw, raw, raw, raw, 1000L, "test"), source: "TEST");
            book.TryFill(order, snapshot).Fills.Should().ContainSingle().Which.FillPrice.Should().Be(price);
            bars.TryFill(order, bar).Fills.Should().ContainSingle().Which.FillPrice.Should().Be(price);
        }
    }

    [Fact]
    public void ImmediateOrCancel_TakesAvailableDepth_ThenCancelsTheRemainder()
    {
        // 150 wanted, 50 + 50 available: two fills, 50 left unfilled and cancelled.
        var result = Model().TryFill(NewOrder(OrderType.Market, 150, tif: TimeInForce.ImmediateOrCancel), Book());

        result.Fills.Select(static f => (f.FilledQuantity, f.FillPrice))
            .Should().Equal((50L, 100.00m), (50L, 100.10m));
        result.UpdatedOrder.FilledQuantity.Should().Be(100);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Cancelled);
        result.RemoveOrder.Should().BeTrue();
    }

    [Fact]
    public void DayOrder_TakesAvailableDepth_AndKeepsWorking()
    {
        var result = Model().TryFill(NewOrder(OrderType.Market, 150), Book());

        result.Fills.Should().HaveCount(2);
        result.UpdatedOrder.FilledQuantity.Should().Be(100);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.PartiallyFilled);
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void FillOrKill_ThatFitsTheFirstLevel_Fills()
    {
        var result = Model().TryFill(NewOrder(OrderType.Market, 50, tif: TimeInForce.FillOrKill), Book());

        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be(100.00m);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled);
        result.RemoveOrder.Should().BeTrue();
    }

    [Fact]
    public void FillOrKill_NeedingTwoLevels_SweepsBothLevelsAndFills()
    {
        // Total depth (50 + 50) covers 100 though neither level does alone.
        var result = Model().TryFill(NewOrder(OrderType.Market, 100, tif: TimeInForce.FillOrKill), Book());

        result.Fills.Select(static f => (f.FilledQuantity, f.FillPrice))
            .Should().Equal((50L, 100.00m), (50L, 100.10m));
        result.UpdatedOrder.FilledQuantity.Should().Be(100);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled);
        result.RemoveOrder.Should().BeTrue();
    }

    [Fact]
    public void FillOrKill_DisallowingPartialFills_NeedingTwoLevels_StillSweepsAndFills()
    {
        var order = NewOrder(OrderType.Market, 100, tif: TimeInForce.FillOrKill, allowPartialFills: false);

        var result = Model().TryFill(order, Book());

        result.Fills.Should().HaveCount(2);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled);
    }

    [Fact]
    public void FillOrKill_Sell_NeedingTwoLevels_SweepsTheBidsAndFills()
    {
        var result = Model().TryFill(NewOrder(OrderType.Market, -100, tif: TimeInForce.FillOrKill), Book());

        result.Fills.Select(static f => (f.FilledQuantity, f.FillPrice))
            .Should().Equal((-50L, 99.90m), (-50L, 99.80m));
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled);
    }

    [Fact]
    public void FillOrKill_WhoseLimitExcludesTheSecondLevel_IsKilledWithoutAFill()
    {
        // Only the 100.00 level is within the limit, and its 50 cannot cover 100.
        var result = Model().TryFill(
            NewOrder(OrderType.Limit, 100, limit: 100.05m, tif: TimeInForce.FillOrKill), Book());

        result.Fills.Should().BeEmpty();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Cancelled);
        result.RemoveOrder.Should().BeTrue();
    }

    [Fact]
    public void FillOrKill_LargerThanTotalDepth_IsKilledWithoutAFill()
    {
        var result = Model().TryFill(NewOrder(OrderType.Market, 101, tif: TimeInForce.FillOrKill), Book());

        result.Fills.Should().BeEmpty();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Cancelled);
        result.RemoveOrder.Should().BeTrue();
    }

    [Fact]
    public void FillOrKill_WithQueueAhead_SweepsTheAdjustedDepthOfEachLevel()
    {
        // Queue-ahead 0.2 leaves 40 per level: 80 fillable in total covers an order of 80.
        var model = new OrderBookFillModel(new FixedCommissionModel(0m), queueAheadFraction: 0.2m);

        var result = model.TryFill(NewOrder(OrderType.Market, 80, tif: TimeInForce.FillOrKill), Book());

        result.Fills.Select(static f => (f.FilledQuantity, f.FillPrice))
            .Should().Equal((40L, 100.00m), (40L, 100.10m));
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Filled);
    }

    /// <summary>
    /// Existing behaviour, pinned and not endorsed: a resting order that disallows partial fills
    /// only fills when a single level can take all of it.
    /// </summary>
    [Fact]
    public void DayOrder_DisallowingPartialFills_NeedingTwoLevels_StaysWorkingUnfilled()
    {
        var result = Model().TryFill(NewOrder(OrderType.Market, 100, allowPartialFills: false), Book());

        result.Fills.Should().BeEmpty();
        result.UpdatedOrder.Status.Should().Be(OrderStatus.Pending);
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void BuyStop_TriggersWhenBestAskReachesTheStop()
    {
        // Best ask 100.00 ≥ stop 100.00: triggered, then a market order against the asks.
        var result = Model().TryFill(NewOrder(OrderType.StopMarket, 50, stop: 100.00m), Book());

        result.WasTriggered.Should().BeTrue();
        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be(100.00m);
    }

    [Fact]
    public void BuyStop_AboveTheBestAsk_DoesNotTrigger()
    {
        var result = Model().TryFill(NewOrder(OrderType.StopMarket, 50, stop: 100.05m), Book());

        result.WasTriggered.Should().BeFalse();
        result.UpdatedOrder.IsTriggered.Should().BeFalse();
        result.Fills.Should().BeEmpty();
        result.RemoveOrder.Should().BeFalse();
    }

    [Fact]
    public void SellStopLimit_Triggers_AndOnlyTakesBidsAtOrAboveTheLimit()
    {
        // Best bid 99.90 ≤ stop 99.90: triggered. Limit 99.85 admits the 99.90 bid (50) only.
        var result = Model().TryFill(NewOrder(OrderType.StopLimit, -80, limit: 99.85m, stop: 99.90m), Book());

        result.WasTriggered.Should().BeTrue();
        result.Fills.Should().ContainSingle();
        result.Fills[0].FilledQuantity.Should().Be(-50);
        result.Fills[0].FillPrice.Should().Be(99.90m);
        result.UpdatedOrder.Status.Should().Be(OrderStatus.PartiallyFilled);
    }

    // Tick 0.25, exact half-ticks round to the even multiple:
    //   100.125 / 0.25 = 400.5 → 400 → 100.00
    //   100.375 / 0.25 = 401.5 → 402 → 100.50
    //   100.10  / 0.25 = 400.4 → 400 → 100.00
    [Theory]
    [InlineData(100.125, 100.00)]
    [InlineData(100.375, 100.50)]
    [InlineData(100.10, 100.00)]
    public void TickRounding_IsTheSame_OnTheOrderBookAndBarModels(double rawPrice, double expected)
    {
        var ticks = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["SPY"] = 0.25m };
        var raw = (decimal)rawPrice;

        var bookFill = Model(ticks).TryFill(NewOrder(OrderType.Market, 10), Book(firstAsk: raw));

        // A flat bar at the same raw price: the midpoint is that price and slippage is zero.
        var barModel = new BarMidpointFillModel(new FixedCommissionModel(0m), slippageBasisPoints: 0m, tickSizes: ticks);
        var bar = MarketEvent.HistoricalBar(At, "SPY",
            new HistoricalBar("SPY", new DateOnly(2024, 1, 2), raw, raw, raw, raw, 1_000_000L, "test"), source: "TEST");
        var barFill = barModel.TryFill(NewOrder(OrderType.Market, 10), bar);

        bookFill.Fills.Should().ContainSingle().Which.FillPrice.Should().Be((decimal)expected);
        barFill.Fills.Should().ContainSingle().Which.FillPrice.Should().Be((decimal)expected);
    }

    [Fact]
    public void SymbolWithoutATickSize_IsNotRounded()
    {
        var ticks = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["QQQ"] = 0.25m };

        var result = Model(ticks).TryFill(NewOrder(OrderType.Market, 10), Book(firstAsk: 100.125m));

        result.Fills.Should().ContainSingle().Which.FillPrice.Should().Be(100.125m);
    }
}
