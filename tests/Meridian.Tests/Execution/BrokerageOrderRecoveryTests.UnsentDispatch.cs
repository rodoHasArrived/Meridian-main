using System.Net.Sockets;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Execution;

public sealed partial class BrokerageOrderRecoveryTests
{
    [Fact]
    public async Task GatewayProvesOrderWasNotSent_RejectsWithoutRecoveryAndKeepsTheAccountTrading()
    {
        using var directory = new RecoveryDirectory();
        var unsent = Request("refused-locally");
        var gateway = new RecoveryGateway
        {
            SubmitResponse = (request, _) => request.ClientOrderId == unsent.ClientOrderId
                ? Task.FromException<ExecutionReport>(new BrokerageRequestNotSentException("The execution stream is unhealthy."))
                : Task.FromResult(Report(request.ClientOrderId!, OrderStatus.Accepted, 0m))
        };
        await using (var oms = CreateOms(gateway, recoveryPath: directory.Path))
        {
            var refused = await oms.PlaceOrderAsync(unsent);
            var next = await oms.PlaceOrderAsync(Request("after-the-refusal"));

            refused.Success.Should().BeFalse();
            refused.RequiresOrderReconciliation.Should().BeFalse("nothing reached the broker, so there is nothing to reconcile");
            refused.ErrorMessage.Should().Contain("execution stream is unhealthy");
            refused.OrderState!.Status.Should().Be(OrderStatus.Rejected);
            oms.GetRecoveryOrders(FundAccountId).Should().NotContain(order => order.OrderId == unsent.ClientOrderId);
            oms.GetOpenOrders().Should().NotContain(order => order.OrderId == unsent.ClientOrderId);
            next.Success.Should().BeTrue("a local refusal must not block the account's later orders");
        }

        var retained = new FileBrokerageOrderRecoveryStore(directory.Path, gateway.GatewayId).Load()
            .Single(order => order.State.OrderId == unsent.ClientOrderId);
        retained.RequiresRecovery.Should().BeFalse();
        retained.State.Status.Should().Be(OrderStatus.Rejected);
        await using var restarted = CreateOms(new RecoveryGateway(), recoveryPath: directory.Path);
        restarted.GetRecoveryOrders(FundAccountId).Should().NotContain(order => order.OrderId == unsent.ClientOrderId,
            "the unsent outcome must survive a restart");
    }

    [Fact]
    public async Task GatewayClaimsNotSentAfterBrokerReportedAFill_StaysUncertain()
    {
        using var directory = new RecoveryDirectory();
        var response = new TaskCompletionSource<ExecutionReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new RecoveryGateway { SubmitResponse = (_, _) => response.Task };
        await using var journal = new ExecutionJournal(directory.Path + "-journal");
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            portfolioState: new PaperTradingPortfolio(100_000m), journal: journal,
            recoveryStore: new FileBrokerageOrderRecoveryStore(directory.Path, gateway.GatewayId));
        await oms.StartAsync();
        var request = Request("contradicted-non-send");

        var submission = oms.PlaceOrderAsync(request);
        await gateway.SubmissionStarted.Task.WaitAsync(Timeout);
        await gateway.PublishAsync(Report(request.ClientOrderId!, OrderStatus.PartiallyFilled, 4m));
        (await ReadFillAsync(oms)).FilledQuantity.Should().Be(4m);
        response.SetException(new BrokerageRequestNotSentException("Nothing was sent."));
        var result = await submission.WaitAsync(Timeout);

        result.RequiresOrderReconciliation.Should().BeTrue("a broker fill outranks the gateway's claim");
        result.OrderState!.Status.Should().Be(OrderStatus.PartiallyFilled);
        oms.GetRecoveryOrders(FundAccountId).Should().ContainSingle(order => order.OrderId == request.ClientOrderId);
        var alerts = new ExecutionAlertService(journal);
        var scope = $"local-paper:{gateway.GatewayId}";
        await alerts.ScanAsync(FundAccountId, scope, (_, _) => 0);
        (await alerts.NotificationsAsync(FundAccountId, scope)).Select(alert => alert.Title)
            .Should().BeEquivalentTo("Order execution observed", "Order submission outcome unknown");
        (await journal.OrdersAsync(FundAccountId, scope: scope)).Should().ContainSingle().Which.FilledQuantity.Should().Be(4m);
        gateway.SubmitCount.Should().Be(1);
    }

    [Fact]
    public async Task TransportFailureFromTheSend_StaysUncertainEvenWhenTheConnectionWasRefused()
    {
        using var directory = new RecoveryDirectory();
        var gateway = new RecoveryGateway
        {
            SubmitResponse = (_, _) => Task.FromException<ExecutionReport>(new HttpRequestException(
                HttpRequestError.ConnectionError, "Connection refused", new SocketException((int)SocketError.ConnectionRefused)))
        };
        await using var oms = CreateOms(gateway, recoveryPath: directory.Path);

        var result = await oms.PlaceOrderAsync(Request("connection-refused"));

        result.RequiresOrderReconciliation.Should().BeTrue();
        result.OrderState!.Status.Should().Be(OrderStatus.PendingNew);
        oms.GetRecoveryOrders(FundAccountId).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GatewayFailure_ReturnsRateCapacityApprovalAndAuditOnlyWhenNothingWasSent(bool notSent)
    {
        using var directory = new RecoveryDirectory();
        var request = Request("settlement") with { Metadata = null };
        var queue = new RiskEscalationQueueService(NullLogger<RiskEscalationQueueService>.Instance,
            options: new RiskEscalationQueueOptions(System.IO.Path.Combine(directory.Path + "-queue", "escalations.json")));
        var parked = queue.Park(request, "review", ruleName: "OrderNotional");
        queue.Approve(parked.EscalationId, actor: "risk-desk");
        queue.TryConsumeApprovals(request with
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RiskEscalationQueueService.ApprovalMetadataKey] = parked.EscalationId
            }
        }).Should().ContainSingle();
        var slot = Substitute.For<IRiskReservation>();
        var risk = RiskValidatorSubstitute.Create();
        risk.ValidateOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(
            RiskValidationResult.Approved() with { ConsumedApprovalId = parked.EscalationId, Reservations = [slot] });
        var gateway = new RecoveryGateway
        {
            SubmitResponse = (_, _) => Task.FromException<ExecutionReport>(notSent
                ? new BrokerageRequestNotSentException("Refused locally.") : new HttpRequestException("Lost response."))
        };
        await using var audit = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(directory.Path + "-audit"), NullLogger<ExecutionAuditTrailService>.Instance);
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            riskValidator: risk, auditTrail: audit, escalationQueue: queue,
            recoveryStore: new FileBrokerageOrderRecoveryStore(directory.Path, gateway.GatewayId));
        await oms.StartAsync();

        await oms.PlaceOrderAsync(request);

        slot.Received(notSent ? 1 : 0).Rollback();
        slot.Received(notSent ? 0 : 1).Commit();
        queue.TryGet(parked.EscalationId)!.Status.Should().Be(
            notSent ? RiskEscalationStatus.Approved : RiskEscalationStatus.Released);
        (await audit.GetRecentAsync(10)).Should().ContainSingle(entry =>
            entry.OrderId == request.ClientOrderId
            && entry.Action == (notSent ? "OrderRejected" : "OrderSubmissionUncertain")
            && entry.Reason == (notSent ? null : OrderManagementSystem.AmbiguousSubmissionReason));
    }
}
