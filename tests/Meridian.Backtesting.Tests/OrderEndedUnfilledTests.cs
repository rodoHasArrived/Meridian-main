using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.FillModels;
using Meridian.Backtesting.Portfolio;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Pins the one definition of a simulated order that stopped working with quantity still open,
/// and that every fill model retires such an order without trading it.
/// </summary>
public sealed class OrderEndedUnfilledTests
{
    private static readonly DateTimeOffset At = new(2024, 3, 4, 14, 30, 0, TimeSpan.Zero);

    private static Order Buy(OrderStatus status) =>
        new(Guid.NewGuid(), "SPY", OrderType.Market, 100L, LimitPrice: null, StopPrice: null, At, Status: status);

    private static MarketEvent Bar() =>
        MarketEvent.HistoricalBar(At, "SPY",
            new HistoricalBar("SPY", new DateOnly(2024, 3, 4), 400m, 402m, 399m, 401m, 100_000L, "test"), source: "TEST");

    private static MarketEvent Book() =>
        MarketEvent.L2Snapshot(At, "SPY", new LOBSnapshot(
            At,
            "SPY",
            Bids: [new OrderBookLevel(OrderBookSide.Bid, 0, 399.99m, 1_000L)],
            Asks: [new OrderBookLevel(OrderBookSide.Ask, 0, 400m, 1_000L)]), source: "TEST");

    [Theory]
    [InlineData(OrderStatus.Pending, false)]
    [InlineData(OrderStatus.PartiallyFilled, false)]
    [InlineData(OrderStatus.Filled, false)]
    [InlineData(OrderStatus.Cancelled, true)]
    [InlineData(OrderStatus.Rejected, true)]
    [InlineData(OrderStatus.Expired, true)]
    public void HasEndedUnfilled_ClassifiesEachStatus(OrderStatus status, bool expected)
    {
        Buy(status).HasEndedUnfilled().Should().Be(expected);
        Enum.GetValues<OrderStatus>().Should().HaveCount(6, "a new status must be classified in the table above");
    }

    [Theory]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Rejected)]
    [InlineData(OrderStatus.Expired)]
    public void EveryFillModel_RetiresAnOrderThatEndedUnfilled_WithoutTradingIt(OrderStatus status)
    {
        var order = Buy(status);
        var commission = new FixedCommissionModel(0m);

        var results = new[]
        {
            new BarMidpointFillModel(commission).TryFill(order, Bar()),
            new MarketImpactFillModel(commission).TryFill(order, Bar()),
            new OrderBookFillModel(commission).TryFill(order, Book())
        };

        foreach (var result in results)
        {
            result.RemoveOrder.Should().BeTrue();
            result.Fills.Should().BeEmpty("a cancelled, rejected or expired order must not trade");
            result.UpdatedOrder.Should().Be(order);
        }
    }

    [Fact]
    public void EveryFillModel_StillTradesAWorkingOrder()
    {
        // Guards the negative side: the shared check must not retire an order that can trade.
        var order = Buy(OrderStatus.Pending);
        var commission = new FixedCommissionModel(0m);

        new BarMidpointFillModel(commission).TryFill(order, Bar()).Fills.Sum(fill => fill.FilledQuantity).Should().Be(100L);
        new OrderBookFillModel(commission).TryFill(order, Book()).Fills.Sum(fill => fill.FilledQuantity).Should().Be(100L);
        new MarketImpactFillModel(commission).TryFill(order, Bar()).Fills.Sum(fill => fill.FilledQuantity).Should().BePositive();
    }

    [Fact]
    public void HasEndedUnfilled_DoesNotChangeTheOrdersPrintedOrSerializedShape()
    {
        var order = Buy(OrderStatus.Cancelled);

        order.ToString().Should().NotContain("EndedUnfilled");
        JsonSerializer.Serialize(order).Should().NotContain("EndedUnfilled");
    }
}
