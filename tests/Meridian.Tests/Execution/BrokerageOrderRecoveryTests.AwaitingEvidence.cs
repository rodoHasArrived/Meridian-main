using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The per-order read behind "retained orders still require authoritative broker recovery":
/// which orders, how much of each is unconfirmed, and that reading it resolves nothing.
/// </summary>
public sealed partial class BrokerageOrderRecoveryTests
{
    [Fact]
    public async Task OrdersAwaitingBrokerEvidence_AfterALostSubmitResponse_NameTheOrderWithNoBrokerIdentity()
    {
        using var directory = new RecoveryDirectory();
        var gateway = new RecoveryGateway
        {
            SubmitResponse = (_, _) => Task.FromException<ExecutionReport>(
                new IOException("Broker accepted the order; the response connection was lost."))
        };
        await using var oms = CreateOms(gateway, recoveryPath: directory.Path);
        var request = Request("awaiting-evidence-lost-response");
        await oms.PlaceOrderAsync(request);

        var awaiting = oms.GetOrdersAwaitingBrokerEvidence(FundAccountId);

        var order = awaiting.Should().ContainSingle().Subject;
        order.State.OrderId.Should().Be(request.ClientOrderId);
        order.State.Status.Should().Be(OrderStatus.PendingNew);
        order.State.Quantity.Should().Be(10m);
        order.State.FilledQuantity.Should().Be(0m);
        order.BrokerOrderId.Should().BeNull("no acknowledgement arrived, so no broker identity was retained");
        order.HasPendingAmendment.Should().BeFalse();
        oms.GetOrdersAwaitingBrokerEvidence(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")).Should().BeEmpty(
            "another account's read never lists this account's orders");
        oms.GetRecoveryOrders(FundAccountId).Should().ContainSingle("reading the list resolves nothing");
        gateway.SubmitCount.Should().Be(1, "reading the list routes nothing");
    }

    [Fact]
    public async Task OrdersAwaitingBrokerEvidence_KeepTheProcessedPartialFill_AndEmptyOnceTheBrokerSettlesTheOrder()
    {
        using var directory = new RecoveryDirectory();
        var response = new TaskCompletionSource<ExecutionReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new RecoveryGateway { SubmitResponse = (_, _) => response.Task };
        await using var oms = CreateOms(gateway, new PaperTradingPortfolio(100_000m), directory.Path);
        var request = Request("awaiting-evidence-partial");

        var submission = oms.PlaceOrderAsync(request);
        await gateway.SubmissionStarted.Task.WaitAsync(Timeout);
        await gateway.PublishAsync(Report(request.ClientOrderId!, OrderStatus.PartiallyFilled, 4m));
        (await ReadFillAsync(oms)).FilledQuantity.Should().Be(4m);
        response.SetException(new IOException("Lost response after the first partial execution."));
        await submission.WaitAsync(Timeout);

        var order = oms.GetOrdersAwaitingBrokerEvidence(FundAccountId).Should().ContainSingle().Subject;
        order.State.Status.Should().Be(OrderStatus.PartiallyFilled);
        order.State.FilledQuantity.Should().Be(4m, "the four shares already booked stay booked");
        (order.State.Quantity - order.State.FilledQuantity).Should().Be(6m, "six of the ten shares are unconfirmed");
        order.BrokerOrderId.Should().Be($"broker-{request.ClientOrderId}");

        await gateway.PublishAsync(Report(request.ClientOrderId!, OrderStatus.Filled, 10m));
        (await ReadFillAsync(oms)).FilledQuantity.Should().Be(6m);
        // The recovery flag clears when the report has been checkpointed, just after the fill is
        // published; wait for the report stream to pass a marker before reading it.
        await DrainThroughMarkerAsync(oms, gateway);

        oms.GetOrdersAwaitingBrokerEvidence(FundAccountId).Should().BeEmpty(
            "the broker's final fill is the evidence the order was waiting for");
    }
}
