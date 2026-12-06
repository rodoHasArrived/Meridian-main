using System.Reflection;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using GatewayExecutionMode = Meridian.Execution.Models.ExecutionMode;

namespace Meridian.Tests.Execution;

/// <summary>
/// Verifies that <see cref="IOrderGateway"/> is a read-only view by construction: the contract and
/// its implementations expose no member that places, cancels or modifies an order, so resolving it
/// cannot bypass the OMS gate stack (<c>IOrderManager</c>). Read-only broker metadata and
/// validation still work so health, capability and blotter surfaces keep working.
/// </summary>
public sealed class OrderGatewayReadOnlyContractTests
{
    private static readonly string[] MutationVerbs =
        ["Submit", "Place", "Send", "Cancel", "Modify", "Amend", "Replace", "Route"];

    [Fact]
    public void Contract_DeclaresOnlyReadOnlyMembers()
    {
        var members = typeof(IOrderGateway)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(member => member is not MethodInfo { IsSpecialName: true })
            .Select(member => member.Name)
            .Order(StringComparer.Ordinal);

        // Adding a member here is a deliberate decision: a mutating one reopens a second order
        // path beside IOrderManager.
        members.Should().Equal(
            nameof(IOrderGateway.BrokerName),
            nameof(IOrderGateway.Capabilities),
            nameof(IOrderGateway.Mode),
            nameof(IOrderGateway.StreamOrderUpdatesAsync),
            nameof(IOrderGateway.ValidateOrderAsync));
    }

    [Fact]
    public void Implementations_ExposeNoOrderMutationMember()
    {
        var implementations = typeof(OrderManagementSystem).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IOrderGateway).IsAssignableFrom(type))
            .ToArray();

        implementations.Should().Contain([typeof(OmsGovernedExecutionOrderGateway), typeof(BrokerageGatewayAdapter)]);
        foreach (var implementation in implementations)
        {
            implementation
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(method => method.Name)
                .Where(name => MutationVerbs.Any(verb => name.StartsWith(verb, StringComparison.Ordinal)))
                .Should().BeEmpty($"{implementation.Name} is a read-only view; orders go through IOrderManager");
        }
    }

    [Fact]
    public async Task UnifiedExecutionView_ReadingItNeverReachesTheGatewayOrderPath()
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("paper");
        await using var view = new OmsGovernedExecutionOrderGateway(gateway);

        _ = view.BrokerName;
        _ = view.Mode;
        _ = view.Capabilities;
        (await view.ValidateOrderAsync(MarketBuy())).IsValid.Should().BeTrue();

        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
        await gateway.DidNotReceive().CancelOrderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnifiedExecutionView_StreamNeverReadsTheGatewayReportQueue()
    {
        // The OMS is the gateway stream's only consumer; the paper simulator hands each report to
        // one reader, so a second reader would take resting-order fills away from the OMS.
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("paper");
        var view = new OmsGovernedExecutionOrderGateway(gateway, () => null);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var updates = new List<Meridian.Execution.Models.OrderStatusUpdate>();
        await foreach (var update in view.StreamOrderUpdatesAsync(cts.Token))
            updates.Add(update);

        updates.Should().BeEmpty();
        gateway.DidNotReceive().StreamExecutionReportsAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void LiveView_WithNullGateway_Throws()
    {
        var act = () => new BrokerageGatewayAdapter(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task LiveView_ReadOnlyMetadata_DelegatesToUnderlyingBroker()
    {
        await using var sut = new BrokerageGatewayAdapter(CreateMockGateway());

        sut.BrokerName.Should().Be("Test Broker");
        sut.Mode.Should().Be(GatewayExecutionMode.Live);
        sut.Capabilities.Should().NotBeNull();
    }

    [Fact]
    public async Task LiveView_ValidationGrantsNoSubmissionPath()
    {
        var gateway = CreateMockGateway();
        await using var sut = new BrokerageGatewayAdapter(gateway);

        var result = await sut.ValidateOrderAsync(MarketBuy());

        result.IsValid.Should().BeTrue();
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
        await gateway.DidNotReceive().CancelOrderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LiveRegistration_ResolvesTheReadOnlyViewOverTheConfiguredBroker()
    {
        var gateway = CreateMockGateway();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBrokerageGateway("test", _ => gateway);
        services.AddBrokerageExecution(config =>
        {
            config.Gateway = "test";
            config.LiveExecutionEnabled = true;
        });
        await using var provider = services.BuildServiceProvider();
        var view = provider.GetRequiredService<IOrderGateway>();

        view.Should().BeOfType<BrokerageGatewayAdapter>();
        view.BrokerName.Should().Be("Test Broker");
        view.Mode.Should().Be(GatewayExecutionMode.Live);
        await gateway.DidNotReceive().SubmitOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private static IBrokerageGateway CreateMockGateway()
    {
        var gateway = Substitute.For<IBrokerageGateway>();
        gateway.BrokerDisplayName.Returns("Test Broker");
        gateway.GatewayId.Returns("test");
        gateway.IsConnected.Returns(true);
        gateway.BrokerageCapabilities.Returns(BrokerageCapabilities.UsEquity());
        return gateway;
    }

    private static OrderRequest MarketBuy(string symbol = "AAPL", decimal qty = 10m) => new()
    {
        Symbol = symbol,
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = qty,
    };
}
