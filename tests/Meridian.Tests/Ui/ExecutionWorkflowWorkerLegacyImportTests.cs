using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using OrderStatus = Meridian.Execution.Sdk.OrderStatus;
using PaperTradingGateway = Meridian.Execution.PaperTradingGateway;

namespace Meridian.Tests.Ui;

/// <summary>The one-time import of orders the journal has never heard of.</summary>
public sealed class ExecutionWorkflowWorkerLegacyImportTests : IDisposable
{
    private static readonly Guid Account = Guid.Parse("0d8ad4d9-6f2f-4c3e-8d1b-2f0f5a9c7e11");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "legacy-import", Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task OrderStillWaitingForItsDispatchFlush_IsNotImportedAsLegacy()
    {
        await using var journal = new ExecutionJournal(_root);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var coverage = Substitute.For<IOrderInstrumentCoverageSource>();
        await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            journal: journal, instrumentCoverage: coverage);
        await oms.StartAsync();
        using var worker = CreateWorker(journal, gateway, orders: oms);
        var ticks = 0;
        IReadOnlyList<ExecutionJournalEntry>? readable = null;
        coverage.IsUsdEquityAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            // Registered, with its first records still in memory: the dispatch record comes next. The
            // market checks look again after that record, so only the first lookup counts.
            if (ticks == 0 && oms.GetOrder("in-flight") is { Status: OrderStatus.PendingNew })
            {
                ticks++;
                readable = await journal.ReadAsync();
                await worker.TickAsync();
            }
            return false;
        });

        (await oms.PlaceOrderAsync(new OrderRequest
        {
            ClientOrderId = "in-flight",
            FundAccountId = Account,
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 1m
        })).Success.Should().BeTrue();

        ticks.Should().Be(1);
        readable.Should().BeEmpty("the import runs while the order is listed but its records are not readable yet");
        (await journal.ReadAsync()).Should().NotContain(entry => entry.Kind == "LegacyOrder");
        (await journal.OrdersAsync(Account)).Should().ContainSingle();
    }

    [Fact]
    public async Task RetainedOrderWithoutAnyJournalEntry_IsImportedOnce()
    {
        await using var journal = new ExecutionJournal(_root);
        await using var gateway = new PaperTradingGateway(NullLogger<PaperTradingGateway>.Instance);
        var orders = Substitute.For<IOrderManager>();
        orders.GetOpenOrders().Returns([new OrderState
        {
            OrderId = "old",
            FundAccountId = Account,
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 1m,
            Status = OrderStatus.Accepted,
            CreatedAt = DateTimeOffset.UtcNow
        }]);
        orders.GetCompletedOrders(500).Returns([]);

        for (var restart = 0; restart < 2; restart++)
        {
            using var worker = CreateWorker(journal, gateway, orders);
            await worker.TickAsync();
        }

        (await journal.ReadAsync()).Where(entry => entry.Kind == "LegacyOrder").Should().ContainSingle(entry => entry.OrderId == "old");
    }

    private static ExecutionWorkflowWorker CreateWorker(ExecutionJournal journal, IExecutionGateway gateway, IOrderManager orders) =>
        new(journal, new ExecutionAlertService(journal),
            new LiveBrokeragePortfolioSyncService(() => null, () => null,
                new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance)),
            Substitute.For<IHttpClientFactory>(), NullLogger<ExecutionWorkflowWorker>.Instance, TimeProvider.System, gateway, orders: orders);
}
