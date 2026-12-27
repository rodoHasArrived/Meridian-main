using FluentAssertions;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// Pins the rule the OMS cancel path and the cancel-all sweep share for reaching a gateway
/// (<see cref="ExecutionGatewayCancellation.CancelByIdentifierAsync"/>).
/// </summary>
public sealed class ExecutionGatewayCancellationTests
{
    [Theory]
    [InlineData(OrderCancellationIdentifierKind.ClientOrderId)]
    [InlineData(OrderCancellationIdentifierKind.BrokerOrderId)]
    public async Task AGatewayWithExplicitNamespaces_IsToldWhichNamespaceTheIdentifierIsIn(
        OrderCancellationIdentifierKind kind)
    {
        var gateway = new ExplicitGateway();
        var identifier = new OrderCancellationIdentifier("ord-7", kind);

        await ((IExecutionGateway)gateway).CancelByIdentifierAsync(identifier, CancellationToken.None);

        gateway.ExplicitCalls.Should().Equal(identifier);
        gateway.BareCalls.Should().BeEmpty("a client value must not be resolved as a broker identifier");
    }

    [Theory]
    [InlineData(OrderCancellationIdentifierKind.ClientOrderId)]
    [InlineData(OrderCancellationIdentifierKind.BrokerOrderId)]
    public async Task AnyOtherGateway_ReceivesTheBareIdentifierValue(OrderCancellationIdentifierKind kind)
    {
        var gateway = new PlainGateway();

        await gateway.CancelByIdentifierAsync(new OrderCancellationIdentifier("ord-7", kind), CancellationToken.None);

        gateway.BareCalls.Should().Equal("ord-7");
    }

    [Fact]
    public async Task TheCallersCancellationToken_ReachesTheGateway()
    {
        var plain = new PlainGateway();
        var explicitGateway = new ExplicitGateway();
        using var cts = new CancellationTokenSource();
        var identifier = new OrderCancellationIdentifier("ord-7", OrderCancellationIdentifierKind.ClientOrderId);

        await plain.CancelByIdentifierAsync(identifier, cts.Token);
        await explicitGateway.CancelByIdentifierAsync(identifier, cts.Token);

        plain.LastToken.Should().Be(cts.Token);
        explicitGateway.LastToken.Should().Be(cts.Token);
    }

    private class PlainGateway : IExecutionGateway
    {
        public List<string> BareCalls { get; } = [];
        public CancellationToken LastToken { get; protected set; }
        public string GatewayId => "test";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<ExecutionReport> SubmitOrderAsync(OrderRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ExecutionReport> CancelOrderAsync(string orderId, CancellationToken ct = default)
        {
            BareCalls.Add(orderId);
            LastToken = ct;
            return Task.FromResult<ExecutionReport>(null!);
        }

        public Task<ExecutionReport> ModifyOrderAsync(
            string orderId, OrderModification modification, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ExecutionReport> StreamExecutionReportsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class ExplicitGateway : PlainGateway, IExplicitOrderCancellationGateway
    {
        public List<OrderCancellationIdentifier> ExplicitCalls { get; } = [];

        public Task<ExecutionReport> CancelOrderAsync(
            OrderCancellationIdentifier identifier, CancellationToken ct = default)
        {
            ExplicitCalls.Add(identifier);
            LastToken = ct;
            return Task.FromResult<ExecutionReport>(null!);
        }
    }
}
