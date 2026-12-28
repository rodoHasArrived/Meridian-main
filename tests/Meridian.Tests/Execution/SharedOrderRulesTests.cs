using FluentAssertions;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

/// <summary>
/// Pins the order rules that the OMS, the kill-switch sweep, margin, TCA and the
/// exposure read models all take from <see cref="OrderStatusFacts"/>,
/// <see cref="ContractSizing"/> and <see cref="OrderQuantities"/>.
/// Expected values are written out by hand, never computed from the production helpers.
/// </summary>
public sealed class SharedOrderRulesTests
{
    [Theory]
    [InlineData(OrderStatus.PendingNew, true, false)]
    [InlineData(OrderStatus.Accepted, true, false)]
    [InlineData(OrderStatus.PartiallyFilled, true, false)]
    [InlineData(OrderStatus.PendingCancel, true, false)]
    [InlineData(OrderStatus.Filled, false, true)]
    [InlineData(OrderStatus.Cancelled, false, true)]
    [InlineData(OrderStatus.Rejected, false, true)]
    [InlineData(OrderStatus.Expired, false, true)]
    [InlineData(OrderStatus.AwaitingApproval, false, false)]
    [InlineData(OrderStatus.Interrupted, false, true)]
    public void EveryStatus_IsClassifiedExplicitly(OrderStatus status, bool working, bool terminal)
    {
        OrderStatusFacts.IsWorking(status).Should().Be(working);
        OrderStatusFacts.IsTerminal(status).Should().Be(terminal);
    }

    [Fact]
    public void StatusTable_CoversEveryEnumMember()
    {
        // A status added to the enum must be classified here before it ships: an unclassified
        // status is silently neither swept by the kill switch nor reclaimable.
        Enum.GetValues<OrderStatus>().Should().HaveCount(10);
    }

    [Fact]
    public void AwaitingApproval_IsNeitherWorkingNorTerminal()
    {
        // A parked intent never reached a gateway. Treating it as working would make the
        // kill-switch sweep try to cancel an order no broker holds; treating it as terminal
        // would let its order id be reused while the approval is still pending.
        OrderStatusFacts.IsWorking(OrderStatus.AwaitingApproval).Should().BeFalse();
        OrderStatusFacts.IsTerminal(OrderStatus.AwaitingApproval).Should().BeFalse();
    }

    [Theory]
    [InlineData("100", "100")]
    [InlineData("50", "50")]
    [InlineData("0.1", "0.1")]
    [InlineData("1", "1")]
    [InlineData("0", "1")]
    [InlineData("-100", "1")]
    public void MultiplierOrOne_KeepsAPositiveMultiplier_AndValuesAnUnstampedOneAsAnOutright(
        string stamped, string expected)
    {
        ContractSizing.MultiplierOrOne(decimal.Parse(stamped, System.Globalization.CultureInfo.InvariantCulture))
            .Should().Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    // 3 option contracts at a 2.50 premium, 100 shares each: 3 x 2.50 x 100 = 750.
    [InlineData("3", "2.50", "100", "750.00")]
    // 2 futures at 4500.25 with a 50 multiplier: 2 x 4500.25 x 50 = 450,025.
    [InlineData("2", "4500.25", "50", "450025.00")]
    // 100 shares at 150 with no multiplier stamped (0): valued as an outright, 15,000.
    [InlineData("100", "150", "0", "15000")]
    public void TradeGrossValue_ScalesByTheStampedMultiplier(
        string quantity, string price, string multiplier, string expected)
    {
        var evt = new TradeExecutedEvent(
            FillId: Guid.NewGuid(),
            OrderId: "ord-1",
            Symbol: "TEST",
            Side: OrderSide.Buy,
            FilledQuantity: D(quantity),
            FillPrice: D(price),
            Commission: 0m,
            RealizedPnl: 0m,
            NewCash: 0m,
            OccurredAt: new DateTimeOffset(2026, 12, 21, 15, 0, 0, TimeSpan.Zero),
            ContractMultiplier: D(multiplier));

        evt.GrossValue.Should().Be(D(expected));
    }

    [Theory]
    // Nothing filled yet: the whole order is left.
    [InlineData("100", "0", "100")]
    // 40 of 100 filled: 60 left.
    [InlineData("100", "40", "60")]
    // Fractional shares: 2.5 ordered, 0.75 filled, 1.75 left.
    [InlineData("2.5", "0.75", "1.75")]
    // Fully filled: nothing left.
    [InlineData("100", "100", "0")]
    // The broker reports 110 filled on an order for 100: nothing is left, and never -10.
    [InlineData("100", "110", "0")]
    // An order amended down to 30 after 40 had filled has nothing left either.
    [InlineData("30", "40", "0")]
    // A zero-quantity row has nothing to fill.
    [InlineData("0", "0", "0")]
    public void Unfilled_IsTheOrderedQuantityNotYetFilled_AndNeverNegative(
        string quantity, string filled, string expected)
    {
        OrderQuantities.Unfilled(D(quantity), D(filled)).Should().Be(D(expected));
    }

    [Fact]
    public void Unfilled_OnAFullyFilledOrder_IsAPlainZeroWhateverScaleTheQuantitiesCarry()
    {
        // Retained and serialized values keep a decimal's scale, so the zero's spelling is part of
        // the rule: every caller gets "0", never "0.00".
        OrderQuantities.Unfilled(100.00m, 100.00m).ToString(System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be("0");
        OrderQuantities.Unfilled(100.00m, 40.00m).ToString(System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be("60.00");
    }

    private static decimal D(string value) =>
        decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
