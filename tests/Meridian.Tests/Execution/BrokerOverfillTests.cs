using System.Collections.Concurrent;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;

namespace Meridian.Tests.Execution;

/// <summary>
/// A broker that reports more executed than an order authorised has over-filled it. The OMS books
/// only the authorised quantity, so the excess must be raised for reconciliation the moment it is
/// reported rather than surfacing only as a later position break.
/// </summary>
public sealed class BrokerOverfillTests
{
    [Fact]
    public async Task StreamedOverfill_BooksTheAuthorisedQuantityAndAuditsTheExcess()
    {
        using var root = new TempRoot();
        var gateway = new StreamingGateway();
        var publisher = new RecordingTradeEventPublisher();
        await using var audit = new ExecutionAuditTrailService(root.Path, NullLogger<ExecutionAuditTrailService>.Instance);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            auditTrail: audit,
            tradeEventPublisher: publisher);
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(Order(100m));
        placed.Success.Should().BeTrue();

        // The broker reports 150 executed against an order for 100.
        await gateway.PublishAsync(Fill(placed.OrderId, cumulative: 150m, price: 10m));
        var overfills = await WaitForOverfillAuditAsync(audit, expected: 1);

        await WaitUntilAsync(() => !publisher.AcceptedEvents.IsEmpty);
        var state = oms.GetOrder(placed.OrderId)!;
        state.Status.Should().Be(OrderStatus.Filled);
        state.FilledQuantity.Should().Be(100m, "nothing authorised the 50 executed beyond the order");
        publisher.AcceptedEvents.Sum(trade => trade.FilledQuantity).Should().Be(100m);

        var entry = overfills.Single();
        entry.Outcome.Should().Be("AttentionRequired");
        entry.OrderId.Should().Be(placed.OrderId);
        entry.Metadata!["reportedFilledQuantity"].Should().Be("150");
        entry.Metadata["authorisedQuantity"].Should().Be("100");
        entry.Metadata["excessQuantity"].Should().Be("50");
        entry.Message.Should().Contain("reconcile the AAPL position");
    }

    [Fact]
    public async Task RepeatedOverfillCumulative_IsAuditedOnce_AndAFurtherAdvanceIsAuditedAgain()
    {
        using var root = new TempRoot();
        var gateway = new StreamingGateway();
        await using var audit = new ExecutionAuditTrailService(root.Path, NullLogger<ExecutionAuditTrailService>.Instance);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            auditTrail: audit,
            tradeEventPublisher: new RecordingTradeEventPublisher());
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(Order(100m));
        await gateway.PublishAsync(Fill(placed.OrderId, cumulative: 150m, price: 10m, execId: "x1"));
        await WaitForOverfillAuditAsync(audit, expected: 1);

        // The same cumulative again (a status resend under a new execution id) is not new evidence.
        await gateway.PublishAsync(Fill(placed.OrderId, cumulative: 150m, price: 10m, execId: "x2"));
        // A further advance is.
        await gateway.PublishAsync(Fill(placed.OrderId, cumulative: 160m, price: 10m, execId: "x3"));
        var overfills = await WaitForOverfillAuditAsync(audit, expected: 2);

        overfills.Select(entry => entry.Metadata!["reportedFilledQuantity"]).Should().BeEquivalentTo(["150", "160"]);
        oms.GetOrder(placed.OrderId)!.FilledQuantity.Should().Be(100m);
    }

    [Fact]
    public async Task OverfillAfterAnAuditFailure_RetriesTheAlertWithoutRebookingTheFill()
    {
        using var root = new TempRoot();
        var gateway = new StreamingGateway();
        var publisher = new RecordingTradeEventPublisher();
        await using var audit = new ExecutionAuditTrailService(root.Path, NullLogger<ExecutionAuditTrailService>.Instance);
        await using var oms = new OrderManagementSystem(
            gateway, NullLogger<OrderManagementSystem>.Instance, auditTrail: audit, tradeEventPublisher: publisher);
        await oms.StartAsync();
        var placed = await oms.PlaceOrderAsync(Order(100m));

        // The audit writer asks for the gateway identity when building the evidence.
        gateway.FailNextIdentityRead();
        await gateway.PublishAsync(Fill(placed.OrderId, 150m, 10m, "initial"));
        await WaitUntilAsync(() => !publisher.AcceptedEvents.IsEmpty);
        (await audit.GetAllAsync()).Should().NotContain(e => e.Action == OrderManagementSystem.BrokerOverfillAuditAction);
        await gateway.PublishAsync(Fill(placed.OrderId, 150m, 10m, "repeated"));
        var alerts = await WaitForOverfillAuditAsync(audit, expected: 1);

        alerts.Should().ContainSingle().Which.Metadata!["excessQuantity"].Should().Be("50");
        publisher.AcceptedEvents.Sum(trade => trade.FilledQuantity).Should().Be(100m);
    }

    [Fact]
    public async Task ReusedTerminalOrderId_StartsANewOverfillHistory()
    {
        using var root = new TempRoot();
        var gateway = new StreamingGateway();
        await using var audit = new ExecutionAuditTrailService(root.Path, NullLogger<ExecutionAuditTrailService>.Instance);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            auditTrail: audit,
            tradeEventPublisher: new RecordingTradeEventPublisher());
        await oms.StartAsync();

        var order = Order(100m) with { ClientOrderId = "reused" };
        var first = await oms.PlaceOrderAsync(order);
        await gateway.PublishAsync(Fill(first.OrderId, 150m, 10m, "first"));
        await WaitForOverfillAuditAsync(audit, expected: 1);
        await WaitUntilAsync(() => oms.GetOrder(first.OrderId)!.Status == OrderStatus.Filled);
        var second = await oms.PlaceOrderAsync(order);
        second.OrderId.Should().Be(first.OrderId);
        await gateway.PublishAsync(Fill(second.OrderId, 120m, 11m, "second"));
        var alerts = await WaitForOverfillAuditAsync(audit, expected: 2);
        alerts.Select(entry => entry.Metadata!["reportedFilledQuantity"]).Should().BeEquivalentTo(["150", "120"]);
    }

    [Fact]
    public async Task ExactFill_RaisesNoOverfill()
    {
        using var root = new TempRoot();
        var gateway = new StreamingGateway();
        await using var audit = new ExecutionAuditTrailService(root.Path, NullLogger<ExecutionAuditTrailService>.Instance);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            auditTrail: audit,
            tradeEventPublisher: new RecordingTradeEventPublisher());
        await oms.StartAsync();

        var placed = await oms.PlaceOrderAsync(Order(100m));
        await gateway.PublishAsync(Fill(placed.OrderId, cumulative: 100m, price: 10m));
        await WaitUntilAsync(() => oms.GetOrder(placed.OrderId)!.Status == OrderStatus.Filled);

        (await audit.GetAllAsync()).Should().NotContain(entry => entry.Action == OrderManagementSystem.BrokerOverfillAuditAction);
    }

    private static OrderRequest Order(decimal quantity) => new()
    {
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = quantity
    };

    private static ExecutionReport Fill(string orderId, decimal cumulative, decimal price, string? execId = null) => new()
    {
        OrderId = orderId,
        ClientOrderId = orderId,
        ExecutionId = execId,
        ReportType = ExecutionReportType.Fill,
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        OrderStatus = OrderStatus.Filled,
        OrderQuantity = 100m,
        FilledQuantity = cumulative,
        FillPrice = price,
        Commission = 0m,
        Timestamp = DateTimeOffset.UtcNow
    };

    private static async Task<IReadOnlyList<ExecutionAuditEntry>> WaitForOverfillAuditAsync(
        ExecutionAuditTrailService audit,
        int expected)
    {
        IReadOnlyList<ExecutionAuditEntry> overfills = [];
        await WaitUntilAsync(async () =>
        {
            overfills = (await audit.GetAllAsync())
                .Where(entry => entry.Action == OrderManagementSystem.BrokerOverfillAuditAction)
                .ToArray();
            return overfills.Count >= expected;
        });
        // Give any further (unexpected) entry a moment to land before the caller counts.
        await Task.Delay(100);
        return (await audit.GetAllAsync())
            .Where(entry => entry.Action == OrderManagementSystem.BrokerOverfillAuditAction)
            .ToArray();
    }

    private static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The OMS did not process the broker report in time.");
            await Task.Delay(20);
        }
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "meridian-tests", "broker-overfill", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class StreamingGateway : IExecutionGateway, IExecutionGatewayModeProvider
    {
        private readonly Channel<ExecutionReport> _reports = Channel.CreateUnbounded<ExecutionReport>();

        private int _failIdentityRead;
        public void FailNextIdentityRead() => Interlocked.Exchange(ref _failIdentityRead, 1);

        public string GatewayId => Interlocked.Exchange(ref _failIdentityRead, 0) == 0
            ? "overfill-test"
            : throw new InvalidOperationException("Audit identity unavailable");

        public bool IsConnected => true;

        public ExecutionMode ExecutionMode => ExecutionMode.Paper;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default) =>
            Task.FromResult(new ExecutionReport
            {
                OrderId = request.ClientOrderId!,
                ClientOrderId = request.ClientOrderId,
                ReportType = ExecutionReportType.New,
                Symbol = request.Symbol,
                Side = request.Side,
                OrderStatus = OrderStatus.Accepted,
                OrderQuantity = request.Quantity,
                FilledQuantity = 0m,
                Timestamp = DateTimeOffset.UtcNow
            });

        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ExecutionReport> ModifyOrderAsync(string orderId, OrderModification modification, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(CancellationToken ct = default) =>
            _reports.Reader.ReadAllAsync(ct);

        public ValueTask PublishAsync(ExecutionReport report) => _reports.Writer.WriteAsync(report);
    }

    private sealed class RecordingTradeEventPublisher : ITradeEventPublisher
    {
        public ConcurrentQueue<TradeExecutedEvent> AcceptedEvents { get; } = new();

        public void Publish(TradeExecutedEvent tradeEvent) => AcceptedEvents.Enqueue(tradeEvent);
    }
}
