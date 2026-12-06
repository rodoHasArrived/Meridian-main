using System.Threading.Channels;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

/// <summary>
/// Coverage for hosted order management and authoritative OMS report consumption.
/// </summary>
public sealed class OrderLifecycleServicesTests
{
    [Fact]
    public async Task HostedService_ForwardsStartAndStopToALifecycleAwareOrderManager()
    {
        var manager = Substitute.For<IOrderManager, IOrderManagementLifecycle>();
        var lifecycle = (IOrderManagementLifecycle)manager;
        var hosted = new OrderManagementHostedService(manager);
        using var cts = new CancellationTokenSource();

        await hosted.StartAsync(cts.Token);
        await hosted.StopAsync(cts.Token);

        await lifecycle.Received(1).StartAsync(cts.Token);
        await lifecycle.Received(1).StopAsync(cts.Token);
    }

    [Fact]
    public async Task HostedService_WithoutLifecycle_CompletesWithoutCallingTheManager()
    {
        var manager = Substitute.For<IOrderManager>();
        var hosted = new OrderManagementHostedService(manager);

        await hosted.StartAsync(CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);

        manager.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task OrderManager_RetainsTheLatestUpdatePerOrderAndStopsOnDispose()
    {
        var updates = Channel.CreateUnbounded<ExecutionReport>();
        var gateway = CreateGateway();
        gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>())
            .Returns(call => updates.Reader.ReadAllAsync(call.Arg<CancellationToken>()));
        await using var manager = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance);

        await manager.StartAsync();
        await manager.StartAsync();
        (await manager.PlaceOrderAsync(CreateOrder("o-1"))).Success.Should().BeTrue();
        (await manager.PlaceOrderAsync(CreateOrder("o-2"))).Success.Should().BeTrue();
        await updates.Writer.WriteAsync(Update("o-1", OrderStatus.PartiallyFilled, ExecutionReportType.PartialFill, 40m));
        await updates.Writer.WriteAsync(Update("o-2", OrderStatus.Rejected, ExecutionReportType.Rejected));
        await WaitUntilAsync(() => manager.GetOrder("o-1")?.FilledQuantity == 40m
            && manager.GetOrder("o-2")?.Status == OrderStatus.Rejected);

        manager.GetAllRetainedOrderStates().Should().HaveCount(2);
        manager.GetOrder("o-1")!.Status.Should().Be(OrderStatus.PartiallyFilled);
        manager.GetOrder("unknown").Should().BeNull();
        gateway.Received(1).StreamExecutionReportsAsync(Arg.Any<CancellationToken>());

        var dispose = manager.DisposeAsync().AsTask();
        (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(dispose,
            "disposing cancels the update stream rather than waiting for the gateway to close it");
    }

    [Fact]
    public async Task OrderManager_StreamFailure_KeepsAlreadyTrackedOrders()
    {
        var updates = Channel.CreateUnbounded<ExecutionReport>();
        var restarted = Channel.CreateUnbounded<ExecutionReport>();
        var streamRestarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = CreateGateway();
        gateway.StreamExecutionReportsAsync(Arg.Any<CancellationToken>())
            .Returns(
                call => updates.Reader.ReadAllAsync(call.Arg<CancellationToken>()),
                call =>
                {
                    streamRestarted.TrySetResult();
                    return restarted.Reader.ReadAllAsync(call.Arg<CancellationToken>());
                });
        await using var manager = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance);

        await manager.StartAsync();
        (await manager.PlaceOrderAsync(CreateOrder("o-1"))).Success.Should().BeTrue();
        await updates.Writer.WriteAsync(Update("o-1", OrderStatus.Filled, ExecutionReportType.Fill, 100m));
        updates.Writer.Complete(new InvalidOperationException("stream broke"));
        await streamRestarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        manager.GetOrder("o-1")!.Status.Should().Be(OrderStatus.Filled);
        manager.GetOrder("o-1")!.FilledQuantity.Should().Be(100m);
    }

    private static IExecutionGateway CreateGateway()
    {
        var gateway = Substitute.For<IExecutionGateway, IExecutionGatewayModeProvider>();
        gateway.GatewayId.Returns("paper-test");
        gateway.IsConnected.Returns(true);
        ((IExecutionGatewayModeProvider)gateway).ExecutionMode.Returns(ExecutionMode.Paper);
        gateway.SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Update(
                call.Arg<OrderRequest>().ClientOrderId!, OrderStatus.Accepted, ExecutionReportType.New)));
        return gateway;
    }

    private static OrderRequest CreateOrder(string orderId) => new()
    {
        ClientOrderId = orderId,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Limit,
        Quantity = 100m,
        LimitPrice = 100m
    };

    private static ExecutionReport Update(
        string orderId, OrderStatus status, ExecutionReportType type, decimal filled = 0m) => new()
        {
            OrderId = orderId,
            ClientOrderId = orderId,
            Symbol = "AAPL",
            Side = OrderSide.Buy,
            OrderStatus = status,
            ReportType = type,
            OrderQuantity = 100m,
            FilledQuantity = filled,
            FillPrice = filled > 0m ? 100m : null,
            Timestamp = DateTimeOffset.UtcNow
        };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }
}
