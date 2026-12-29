using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// How a retained order with an unknown broker outcome is described to the operator: the open
/// question is named from the retained state alone, and the unconfirmed quantity is the order
/// less the fill already processed.
/// </summary>
public sealed class TradingBrokerageOrdersAwaitingEvidenceTests
{
    private static readonly DateTimeOffset Created = new(2026, 12, 18, 14, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(OrderStatus.PendingNew, null, false, "SubmissionOutcome")]
    [InlineData(OrderStatus.PendingNew, "broker-1", false, "WorkingOrderUnverified")]
    [InlineData(OrderStatus.PendingCancel, "broker-1", false, "CancelOutcome")]
    [InlineData(OrderStatus.Accepted, "broker-1", false, "WorkingOrderUnverified")]
    [InlineData(OrderStatus.PartiallyFilled, "broker-1", false, "WorkingOrderUnverified")]
    [InlineData(OrderStatus.Cancelled, "broker-1", false, "TerminalOutcomeUnverified")]
    [InlineData(OrderStatus.Expired, "broker-1", false, "TerminalOutcomeUnverified")]
    [InlineData(OrderStatus.Filled, "broker-1", false, "TerminalOutcomeUnverified")]
    [InlineData(OrderStatus.Rejected, null, false, "TerminalOutcomeUnverified")]
    [InlineData(OrderStatus.Accepted, "broker-1", true, "AmendmentOutcome")]
    [InlineData(OrderStatus.PendingCancel, "broker-1", true, "AmendmentOutcome")]
    public void Describe_NamesTheOpenQuestionFromTheRetainedState(
        OrderStatus status, string? brokerOrderId, bool pendingAmendment, string expected)
    {
        var rows = TradingOperatorReadinessService.DescribeOrdersAwaitingBrokerEvidence(
            [new BrokerageOrderAwaitingEvidence(State("order-1", status, 100m, 0m), brokerOrderId, pendingAmendment)]);

        rows.Should().ContainSingle().Which.Uncertainty.Should().Be(expected);
        rows[0].LastKnownStatus.Should().Be(status.ToString());
        rows[0].Detail.Should().NotBeNullOrWhiteSpace();
        if (brokerOrderId is not null)
            rows[0].Detail.Should().NotContain("no acknowledgement", "a retained broker identity is an acknowledgement");
    }

    [Fact]
    public void Describe_ReportsTheUnconfirmedQuantityAsOrderLessProcessedFill()
    {
        var rows = TradingOperatorReadinessService.DescribeOrdersAwaitingBrokerEvidence(
        [
            new BrokerageOrderAwaitingEvidence(State("partial", OrderStatus.PartiallyFilled, 250m, 100m), "broker-partial", false),
            new BrokerageOrderAwaitingEvidence(State("unsent", OrderStatus.PendingNew, 40m, 0m), null, false)
        ]);

        rows.Should().HaveCount(2);
        rows[0].Should().BeEquivalentTo(new
        {
            OrderId = "partial",
            BrokerOrderId = "broker-partial",
            Symbol = "AAPL",
            Side = "Sell",
            Quantity = 250m,
            FilledQuantity = 100m,
            UnconfirmedQuantity = 150m,
            StrategyId = "strategy-a",
            RunId = "run-a",
            CreatedAt = Created
        });
        rows[1].BrokerOrderId.Should().BeNull("an order with no retained acknowledgement has no broker identity to show");
        rows[1].UnconfirmedQuantity.Should().Be(40m);
    }

    [Fact]
    public void Describe_NeverReportsANegativeUnconfirmedQuantity()
    {
        // A broker can report a cumulative fill above the order's last known quantity after a
        // reduced replace; the reserved remainder is then nothing, not a negative amount.
        var rows = TradingOperatorReadinessService.DescribeOrdersAwaitingBrokerEvidence(
            [new BrokerageOrderAwaitingEvidence(State("overfilled", OrderStatus.PartiallyFilled, 50m, 60m), "broker-x", true)]);

        rows[0].UnconfirmedQuantity.Should().Be(0m);
        rows[0].FilledQuantity.Should().Be(60m, "the processed fill is reported as it is");
    }

    [Fact]
    public void Describe_NoOrders_IsAnEmptyListRatherThanUnknown()
    {
        TradingOperatorReadinessService.DescribeOrdersAwaitingBrokerEvidence([]).Should().BeEmpty();
    }

    private static OrderState State(string orderId, OrderStatus status, decimal quantity, decimal filled) => new()
    {
        OrderId = orderId,
        Symbol = "AAPL",
        Side = OrderSide.Sell,
        Type = OrderType.Limit,
        Quantity = quantity,
        FilledQuantity = filled,
        LimitPrice = 150m,
        Status = status,
        CreatedAt = Created,
        LastUpdatedAt = Created.AddMinutes(1),
        StrategyId = "strategy-a",
        RunId = "run-a"
    };
}
