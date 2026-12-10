using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Execution;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Tests.Infrastructure.Providers.Simulation;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>Real HTTP gateway → retained dispatch recovery → OMS → portfolio/accounting handoff.</summary>
[Trait("Category", "Unit")]
public sealed class ProviderSimulationRecoveryTests
{
    [Theory]
    [InlineData("partially_filled")]
    [InlineData("canceled")]
    public async Task WireMock_RecoveredCumulativeFill_DuplicateObservationHasOneEconomicEffect(string brokerStatus)
    {
        var world = new SyntheticBrokerageWorld();
        var accountId = Guid.Parse("00000000-0000-0000-0000-000000000701");
        var directory = Path.Combine(Path.GetTempPath(), "meridian-oss01-recovery", Guid.NewGuid().ToString("N"));
        try
        {
            using var simulation = new ProviderSimulation(new("execution-recovery-" + brokerStatus, 1,
                "paper-api.alpaca.markets", [
                new("GET", "/v2/account", 200, world.AccountJson()),
                new("GET", "/v2/orders:by_client_order_id", 200, world.OrderJson(brokerStatus),
                    "client_order_id", world.ClientOrderId),
                new("GET", "/v2/orders:by_client_order_id", 200, world.OrderJson(brokerStatus),
                    "client_order_id", world.ClientOrderId)
            ], ClockUtc: SyntheticBrokerageWorld.ObservedAt));
            using var handler = simulation.CreateHandler();
            await using var gateway = new AlpacaBrokerageGateway(new ClientFactory(handler),
                new AlpacaOptions(KeyId: "synthetic-key", SecretKey: "synthetic-secret", UseSandbox: true),
                NullLogger<AlpacaBrokerageGateway>.Instance);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await gateway.ConnectAsync(deadline.Token);

            // A restart after uncertain dispatch has retained the original account/client identity.
            var path = Path.Combine(directory, "orders.json");
            var retained = new FileBrokerageOrderRecoveryStore(path, "alpaca");
            retained.BindScope(((IBrokerageConnectionState)gateway).ScopeIdentity!);
            retained.Save(new RetainedBrokerageOrder(new OrderState
            {
                OrderId = world.ClientOrderId,
                Symbol = world.Symbol,
                FundAccountId = accountId,
                Side = OrderSide.Buy,
                Type = OrderType.Limit,
                Quantity = 10m,
                LimitPrice = 100m,
                Status = OrderStatus.PendingNew,
                CreatedAt = SyntheticBrokerageWorld.ObservedAt
            }, null, true));
            var reopened = new FileBrokerageOrderRecoveryStore(path, "alpaca");
            var portfolio = new PaperTradingPortfolio(1_000m);
            var accounting = new RecordingAccountingHandoff();
            await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
                portfolioState: portfolio, recoveryStore: reopened, tradeEventPublisher: accounting);
            await oms.StartAsync(deadline.Token);
            var recovery = new BrokerageExecutionReconciliationService(NullLogger<BrokerageExecutionReconciliationService>.Instance);

            await recovery.RecoverOrdersAsync(gateway, oms, accountId, deadline.Token);
            await recovery.RecoverOrdersAsync(gateway, oms, accountId, deadline.Token);

            oms.GetOrder(world.ClientOrderId)!.FilledQuantity.Should().Be(4m);
            oms.GetOrder(world.ClientOrderId)!.Status.Should().Be(
                brokerStatus == "canceled" ? OrderStatus.Cancelled : OrderStatus.PartiallyFilled);
            oms.GetRecoveryOrders(accountId).Should().BeEmpty();
            portfolio.Positions[world.Symbol].Quantity.Should().Be(4L);
            portfolio.Cash.Should().Be(600m, "a repeated cumulative observation must not spend the 400 USD twice");
            accounting.Events.Should().ContainSingle("duplicate broker observations must not create duplicate accounting handoffs");
            OfflineProviderCertification.Check(simulation.ScenarioId, simulation, true).Outcome.Should().Be(CertificationOutcome.Passed);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingAccountingHandoff : ITradeEventPublisher
    {
        public ConcurrentQueue<TradeExecutedEvent> Events { get; } = new();
        public void Publish(TradeExecutedEvent tradeEvent) => Events.Enqueue(tradeEvent);
    }
}
