using FluentAssertions;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Portfolio;
using Meridian.Contracts.Domain.Enums;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.Tests;

public sealed class FillPriceBoundaryTests
{
    private static readonly DateTimeOffset At = new(2025, 1, 2, 21, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, decimal> Ticks = new() { ["SPY"] = 0.05m };

    private static MarketEvent Bar(decimal open) => MarketEvent.HistoricalBar(At, "SPY",
        new HistoricalBar("SPY", new DateOnly(2025, 1, 2), open, 102m, 98m, 100m, 100_000, "test"), source: "TEST");

    private static MarketEvent Book(bool twoLevels = false) => MarketEvent.L2Snapshot(At, "SPY",
        new LOBSnapshot(At, "SPY",
            Bids: [new OrderBookLevel(OrderBookSide.Bid, 0, 100.02m, 50)],
            Asks: twoLevels
                ? [new OrderBookLevel(OrderBookSide.Ask, 0, 100m, 10),
                   new OrderBookLevel(OrderBookSide.Ask, 1, 100.03m, 10)]
                : [new OrderBookLevel(OrderBookSide.Ask, 0, 100.03m, 50)]), source: "TEST");

    private static Order Limit(long quantity, decimal limit, TimeInForce duration = TimeInForce.Day) =>
        new(Guid.NewGuid(), "SPY", OrderType.Limit, quantity, limit, null, At.AddMinutes(-1), TimeInForce: duration);

    [Theory]
    [InlineData(10, false)]
    [InlineData(-10, false)]
    [InlineData(10, true)]
    [InlineData(-10, true)]
    public void Limit_UnsafeTickCannotInventAnExecutablePrice(int quantity, bool book)
    {
        var buy = quantity > 0;
        var order = Limit(quantity, buy ? 100.03m : 100.02m);
        var commission = new FixedCommissionModel(1m);
        var result = book
            ? new OrderBookFillModel(commission, Ticks).TryFill(order, Book())
            : new BarMidpointFillModel(commission, tickSizes: Ticks).TryFill(order, Bar(buy ? 101m : 99m));

        result.Fills.Should().BeEmpty();
        result.RemoveOrder.Should().BeFalse();
        result.UpdatedOrder.CommissionCharged.Should().Be(0m);
        result.UpdatedOrder.FilledNotional.Should().Be(0m);
        result.UpdatedOrder.FilledQuantity.Should().Be(0);
    }

    [Theory]
    [InlineData(TimeInForce.FillOrKill, 0)]
    [InlineData(TimeInForce.ImmediateOrCancel, 10)]
    [InlineData(TimeInForce.Day, 10)]
    public void Book_OnlyAdmittedTicksCountTowardDepth(TimeInForce duration, int filled)
    {
        var model = new OrderBookFillModel(new FixedCommissionModel(1m), Ticks);
        var result = model.TryFill(Limit(20, 100.03m, duration), Book(twoLevels: true));

        result.UpdatedOrder.FilledQuantity.Should().Be(filled);
        result.Fills.Sum(f => f.FilledQuantity).Should().Be(filled);
        result.UpdatedOrder.FilledNotional.Should().Be(filled * 100m);
        result.UpdatedOrder.CommissionCharged.Should().Be(filled == 0 ? 0m : 1m);
        result.RemoveOrder.Should().Be(duration != TimeInForce.Day);
        result.UpdatedOrder.Status.Should().Be(duration == TimeInForce.Day
            ? OrderStatus.PartiallyFilled : OrderStatus.Cancelled);
    }

    [Fact]
    public void StopLimit_UnsafeTickRetainsTriggerForLaterExecutableBar()
    {
        var model = new BarMidpointFillModel(new FixedCommissionModel(), tickSizes: Ticks);
        var order = Limit(10, 100.03m) with { Type = OrderType.StopLimit, StopPrice = 100m };

        var first = model.TryFill(order, Bar(99m));
        first.Fills.Should().BeEmpty();
        first.WasTriggered.Should().BeTrue();
        first.UpdatedOrder.IsTriggered.Should().BeTrue();
        first.RemoveOrder.Should().BeFalse();
        var second = model.TryFill(first.UpdatedOrder, Bar(100m));
        second.Fills.Should().ContainSingle().Which.FillPrice.Should().Be(100m);
        second.WasTriggered.Should().BeFalse();
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    public void Impact_FourDecimalRoundingCannotCrossTheLimit(int quantity)
    {
        var model = new MarketImpactFillModel(new FixedCommissionModel(), impactCoefficient: 0m);
        var order = Limit(quantity, quantity > 0 ? 100.00006m : 100.00004m);
        model.TryFill(order, Bar(quantity > 0 ? 101m : 99m)).Fills.Should().BeEmpty();
    }

    [Fact]
    public void Replay_GridEvidence_KeepsOnlyOpeningAndInWindowChangesIncludingNull()
    {
        var id = Guid.NewGuid();
        var history = new ReplayTickHistory();
        history.Add("SPY", id,
        [
            new(id, 1m, .10m, null, null, null, null, At.AddMinutes(-3)),
            new(id, 1m, .05m, null, null, null, null, At.AddMinutes(-1)),
            new(id, 1m, null, null, null, null, null, At.AddMinutes(1)),
            new(id, 1m, .01m, null, null, null, null, At.AddMinutes(2))
        ]);

        var inputs = history.Window("spy", At, At.AddMinutes(1));
        inputs.Select(row => row.TickSize).Should().Equal(.05m, null);
        history.TickAt("SPY", At.AddMinutes(1)).Should().Be(0m);
        history.TickAt("SPY", At).Should().Be(.05m);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    public void Replay_ImpactUsesTheGridAtTheAttemptAndFallsBackToFourPlaces(int quantity)
    {
        var id = Guid.NewGuid();
        var history = new ReplayTickHistory();
        history.Add("SPY", id,
        [
            new(id, 1m, 0.05m, null, null, null, null, At),
            new(id, 1m, null, null, null, null, null, At.AddMinutes(1))
        ]);
        var model = new MarketImpactFillModel(new FixedCommissionModel(), impactCoefficient: 0m)
        { TickHistory = history };
        var order = Limit(quantity, quantity > 0 ? 100.03m : 100.02m);
        var bar = Bar(quantity > 0 ? 101m : 99m);
        var blocked = model.TryFill(order, bar);
        blocked.Fills.Should().BeEmpty();
        model.TryFill(blocked.UpdatedOrder, bar with { Timestamp = At.AddMinutes(1) }).Fills
            .Should().ContainSingle().Which.FillPrice.Should().Be(order.LimitPrice!.Value);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-10)]
    public void ConservativeStop_RoundingCannotImproveOnActivation(int quantity)
    {
        var buy = quantity > 0;
        var order = new Order(Guid.NewGuid(), "SPY", OrderType.StopMarket, quantity, null,
            buy ? 100.02m : 100.03m, At.AddMinutes(-1));
        var model = new BarMidpointFillModel(new FixedCommissionModel(), slippageBasisPoints: 0m, tickSizes: Ticks);
        var fill = model.TryFill(order, Bar(buy ? 99m : 101m)).Fills.Should().ContainSingle().Which;
        fill.FillPrice.Should().Be(buy ? 100.05m : 100m);
    }

    [Fact]
    public void Book_RoundingCannotAdmitAnAskAboveTheRawLimit()
    {
        var model = new OrderBookFillModel(new FixedCommissionModel(),
            new Dictionary<string, decimal> { ["SPY"] = 0.10m });
        model.TryFill(Limit(10, 100.02m), Book()).Fills.Should().BeEmpty();
    }

    [Fact]
    public void Midpoint_ExcessiveSlippageCannotBookANonPositiveSell()
    {
        var model = new BarMidpointFillModel(new FixedCommissionModel(), slippageBasisPoints: 10_000m);
        var order = new Order(Guid.NewGuid(), "SPY", OrderType.Market, -10, null, null, At.AddMinutes(-1));
        model.TryFill(order, Bar(100m)).Fills.Should().BeEmpty();
    }
}
