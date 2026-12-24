using System.Text;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Prometheus;
using Xunit;

namespace Meridian.Tests.Execution;

public sealed class OrderSubmitTimingTests : IDisposable
{
    private readonly CollectorRegistry _registry = Metrics.NewCustomRegistry();
    private readonly Histogram _histogram;
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-submit-timing-").FullName;

    public OrderSubmitTimingTests() => _histogram = OrderSubmitMetrics.Create(Metrics.WithCustomRegistry(_registry));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task AcceptedOrder_RecordsEachPhaseItWentThroughOnce()
    {
        await using var oms = await CreateOmsAsync(Gateway(OrderStatus.Accepted), ApprovingRisk(), withRecoveryStore: true);

        var result = await oms.PlaceOrderAsync(Request("accepted-1"));
        result.Success.Should().BeTrue(result.ErrorMessage);

        Samples().Should().BeEquivalentTo(
            "gate_wait/accepted=1", "risk/accepted=1", "journal/accepted=1", "dispatch/accepted=1", "total/accepted=1");
        _histogram.WithLabels("total", "accepted").Sum.Should().BeGreaterThanOrEqualTo(
            _histogram.WithLabels("dispatch", "accepted").Sum);
    }

    [Fact]
    public async Task RiskRejection_RecordsOnlyThePhasesReached()
    {
        var risk = Substitute.For<IRiskValidator>();
        risk.ValidateOrderAsync(default!, default).ReturnsForAnyArgs(RiskValidationResult.Rejected("limit"));
        risk.ValidateResolvedOrderAsync(default!, default).ReturnsForAnyArgs(RiskValidationResult.Rejected("limit"));
        await using var oms = await CreateOmsAsync(Gateway(OrderStatus.Accepted), risk);

        (await oms.PlaceOrderAsync(Request("rejected-1"))).Success.Should().BeFalse();

        Samples().Should().BeEquivalentTo("gate_wait/rejected=1", "risk/rejected=1", "total/rejected=1");
    }

    [Fact]
    public async Task BrokerRejectionAndLostAcknowledgement_AreToldApart()
    {
        await using (var refusing = await CreateOmsAsync(Gateway(OrderStatus.Rejected), risk: null))
            (await refusing.PlaceOrderAsync(Request("refused-1"))).Success.Should().BeFalse();
        var failing = Gateway(OrderStatus.Accepted, new IOException("connection lost"));
        await using (var lost = await CreateOmsAsync(failing, risk: null))
            (await lost.PlaceOrderAsync(Request("lost-1"))).RequiresOrderReconciliation.Should().BeTrue();

        Samples().Should().BeEquivalentTo(
            "gate_wait/rejected=1", "dispatch/rejected=1", "total/rejected=1",
            "gate_wait/error=1", "dispatch/error=1", "total/error=1");
    }

    [Fact]
    public async Task ThrownSubmission_IsAnErrorAndStillThrows()
    {
        await using var oms = await CreateOmsAsync(Gateway(OrderStatus.Accepted), risk: null);

        var submit = () => oms.PlaceOrderAsync(Request("cancelled-1"), new CancellationToken(canceled: true));

        await submit.Should().ThrowAsync<OperationCanceledException>();
        Samples().Should().Contain("total/error=1").And.NotContain(sample => sample.StartsWith("dispatch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MetricFailure_DoesNotChangeTheOrderResult()
    {
        // WithLabels throws: this histogram does not have the expected labels.
        var broken = Metrics.WithCustomRegistry(Metrics.NewCustomRegistry()).CreateHistogram("broken", "broken");
        await using var oms = await CreateOmsAsync(Gateway(OrderStatus.Accepted), ApprovingRisk(), histogram: broken);

        (await oms.PlaceOrderAsync(Request("unmeasured-1"))).Success.Should().BeTrue();
    }

    [Fact]
    public async Task ExportedSeries_CarryNoOrderIdentityAndCoverTheExpectedRange()
    {
        await using var oms = await CreateOmsAsync(Gateway(OrderStatus.Accepted), ApprovingRisk());
        await oms.PlaceOrderAsync(Request("private-order-id"));

        await using var stream = new MemoryStream();
        await _registry.CollectAndExportAsTextAsync(stream);
        var exported = Encoding.UTF8.GetString(stream.ToArray());

        exported.Should().Contain("mdc_order_submit_duration_seconds_bucket{phase=\"total\",outcome=\"accepted\",le=\"0.0001\"}")
            .And.Contain("mdc_order_submit_duration_seconds_bucket{phase=\"total\",outcome=\"accepted\",le=\"10\"}")
            .And.NotContain("private-order-id").And.NotContain("SYN");
    }

    [Fact]
    public void DefaultMetric_IsRegisteredForTheHostScrapeEndpoint()
    {
        var before = OrderSubmitMetrics.Duration.WithLabels("total", "accepted").Count;

        new OrderSubmitTiming().Complete(new OrderResult { OrderId = "synthetic", Success = true });

        OrderSubmitMetrics.Duration.WithLabels("total", "accepted").Count.Should().BeGreaterThan(before);
    }

    private IEnumerable<string> Samples() => _histogram.GetAllLabelValues()
        .Select(labels => $"{labels[0]}/{labels[1]}={_histogram.WithLabels(labels).Count}");

    private async Task<OrderManagementSystem> CreateOmsAsync(
        IExecutionGateway gateway, IRiskValidator? risk, bool withRecoveryStore = false, Histogram? histogram = null)
    {
        var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance, riskValidator: risk,
            recoveryStore: withRecoveryStore ? new FileBrokerageOrderRecoveryStore(Path.Combine(_root, "orders.json"), gateway.GatewayId) : null)
        {
            SubmitDuration = histogram ?? _histogram
        };
        await oms.StartAsync();
        return oms;
    }

    private static IRiskValidator ApprovingRisk()
    {
        var risk = Substitute.For<IRiskValidator>();
        risk.ValidateOrderAsync(default!, default).ReturnsForAnyArgs(RiskValidationResult.Approved());
        risk.ValidateResolvedOrderAsync(default!, default).ReturnsForAnyArgs(RiskValidationResult.Approved());
        return risk;
    }

    private static IExecutionGateway Gateway(OrderStatus status, Exception? failure = null)
    {
        var gateway = Substitute.For<IExecutionGateway, IExecutionGatewayModeProvider>();
        ((IExecutionGatewayModeProvider)gateway).ExecutionMode.Returns(ExecutionMode.Paper);
        gateway.GatewayId.Returns("synthetic");
        gateway.IsConnected.Returns(true);
        gateway.StreamExecutionReportsAsync(default).ReturnsForAnyArgs(call => Pending(call.Arg<CancellationToken>()));
        gateway.SubmitOrderAsync(default!, default).ReturnsForAnyArgs(call => failure is not null ? Task.FromException<ExecutionReport>(failure) : Task.FromResult(new ExecutionReport
        {
            OrderId = call.Arg<OrderRequest>().ClientOrderId!,
            ClientOrderId = call.Arg<OrderRequest>().ClientOrderId,
            Symbol = "SYN",
            Side = OrderSide.Buy,
            OrderStatus = status,
            ReportType = status == OrderStatus.Rejected ? ExecutionReportType.Rejected : ExecutionReportType.New,
            OrderQuantity = 10m,
            Timestamp = DateTimeOffset.UtcNow
        }));
        return gateway;
    }

    private static async IAsyncEnumerable<ExecutionReport> Pending(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    private static OrderRequest Request(string clientOrderId) => new()
    {
        ClientOrderId = clientOrderId,
        Symbol = "SYN",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = 10m,
        LimitPrice = 150m
    };
}
