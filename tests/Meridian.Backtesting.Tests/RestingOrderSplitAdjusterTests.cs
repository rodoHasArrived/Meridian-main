using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// backtesting-001: in the default stored-action mode a split must carry resting orders onto the
/// post-split share count and price scale, rather than leave a pre-split stop to trigger on the
/// first post-split bar for the pre-split quantity.
/// </summary>
public sealed class RestingOrderSplitAdjusterTests
{
    private static readonly DateTimeOffset ExDate = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);

    [Fact]
    public void TwoForOneSplit_HalvesPriceLevelsAndDoublesQuantityOfARestingGtcStop()
    {
        var stop = Resting("AAPL", OrderType.StopMarket, quantity: -100, stopPrice: 190m);
        var orders = new List<Order> { stop };

        RestingOrderSplitAdjuster.Adjust(orders, Split("AAPL", 2m));

        orders[0].Quantity.Should().Be(-200);
        orders[0].StopPrice.Should().Be(95m, "a stop at 190 on a 200 stock must not fire on the post-split 100 bar");
        orders[0].OrderId.Should().Be(stop.OrderId);
    }

    [Fact]
    public void ReverseSplit_ScalesLimitBracketAndFilledQuantity()
    {
        var order = Resting("XYZ", OrderType.Limit, quantity: 300, limitPrice: 2m) with
        {
            FilledQuantity = 100,
            TakeProfitPrice = 3m,
            StopLossPrice = 1.5m
        };
        var orders = new List<Order> { order };

        RestingOrderSplitAdjuster.Adjust(orders, Split("XYZ", 0.1m, AssetEventType.ReverseSplit));

        orders[0].Quantity.Should().Be(30);
        orders[0].FilledQuantity.Should().Be(10);
        orders[0].LimitPrice.Should().Be(20m);
        orders[0].TakeProfitPrice.Should().Be(30m);
        orders[0].StopLossPrice.Should().Be(15m);
    }

    [Fact]
    public void Split_LeavesOtherSymbolsAndNonSplitEventsUntouched()
    {
        var other = Resting("MSFT", OrderType.Limit, quantity: 10, limitPrice: 400m);
        var same = Resting("AAPL", OrderType.Limit, quantity: 10, limitPrice: 200m);
        var orders = new List<Order> { other, same };

        RestingOrderSplitAdjuster.Adjust(orders, new AssetEvent(ExDate, "AAPL", AssetEventType.Dividend, CashPerShare: 0.25m));
        RestingOrderSplitAdjuster.Adjust(orders, Split("AAPL", 2m));

        orders[0].Should().BeSameAs(other);
        orders[1].LimitPrice.Should().Be(100m);
    }

    [Fact]
    public void ReverseSplit_ThatWouldLeaveAFractionalShare_FailsClosed()
    {
        var orders = new List<Order> { Resting("XYZ", OrderType.Limit, quantity: 15, limitPrice: 2m) };

        var act = () => RestingOrderSplitAdjuster.Adjust(orders, Split("XYZ", 0.1m, AssetEventType.ReverseSplit));

        act.Should().Throw<NotSupportedException>().WithMessage("*cancel it before the ex-date*");
    }

    private static AssetEvent Split(string symbol, decimal factor, AssetEventType type = AssetEventType.Split)
        => new(ExDate, symbol, type, PositionFactor: factor);

    private static Order Resting(string symbol, OrderType type, long quantity, decimal? limitPrice = null, decimal? stopPrice = null)
        => new(Guid.NewGuid(), symbol, type, quantity, limitPrice, stopPrice, ExDate.AddDays(-5), TimeInForce.GoodTilCancelled);
}
