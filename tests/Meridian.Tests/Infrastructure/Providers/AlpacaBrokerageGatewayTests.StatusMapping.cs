using FluentAssertions;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaBrokerageGatewayTests
{
    // Every status Alpaca documents for an order. Open-but-not-trading statuses stay working
    // (Accepted) so a kill-switch sweep still cancels them; replaced and held keep their PendingNew
    // reading because the modification flow and bracket legs resolve them separately.
    [Theory]
    [InlineData("new", OrderStatus.Accepted)]
    [InlineData("accepted", OrderStatus.Accepted)]
    [InlineData("accepted_for_bidding", OrderStatus.Accepted)]
    [InlineData("pending_new", OrderStatus.PendingNew)]
    [InlineData("held", OrderStatus.PendingNew)]
    [InlineData("replaced", OrderStatus.PendingNew)]
    [InlineData("pending_replace", OrderStatus.Accepted)]
    [InlineData("partially_filled", OrderStatus.PartiallyFilled)]
    [InlineData("filled", OrderStatus.Filled)]
    [InlineData("done_for_day", OrderStatus.Accepted)]
    [InlineData("stopped", OrderStatus.Accepted)]
    [InlineData("suspended", OrderStatus.Accepted)]
    [InlineData("calculated", OrderStatus.Accepted)]
    [InlineData("pending_cancel", OrderStatus.PendingCancel)]
    [InlineData("canceled", OrderStatus.Cancelled)]
    [InlineData("expired", OrderStatus.Expired)]
    [InlineData("rejected", OrderStatus.Rejected)]
    public async Task GetOpenOrdersAsync_MapsEveryDocumentedAlpacaStatus(string alpacaStatus, OrderStatus expected)
    {
        var sut = CreateSut(new CapturingStubHandler(_ => { }, _ => BuildJson(new object[] { OpenOrder("o-1", alpacaStatus) })));

        var orders = await sut.GetOpenOrdersAsync();

        orders.Single().Status.Should().Be(expected);
        Meridian.Infrastructure.Adapters.Alpaca.AlpacaBrokerageGateway.UnrecognisedAlpacaStatusesSeen.Should().NotContain(alpacaStatus,
            "a documented status must not reach the unrecognised-status arm");
        await sut.DisposeAsync();
    }

    [Fact]
    public async Task GetOpenOrdersAsync_UnmodelledStatus_StaysWorkingAndIsRecorded()
    {
        var status = $"novel_status_{Guid.NewGuid():N}";
        var sut = CreateSut(new CapturingStubHandler(_ => { }, _ => BuildJson(new object[] { OpenOrder("o-2", status) })));

        var orders = await sut.GetOpenOrdersAsync();

        orders.Single().Status.Should().Be(OrderStatus.PendingNew,
            "an order in a status Meridian does not model is still treated as working, so the kill switch cancels it");
        Meridian.Infrastructure.Adapters.Alpaca.AlpacaBrokerageGateway.UnrecognisedAlpacaStatusesSeen.Should().Contain(status);
        await sut.DisposeAsync();
    }

    private static object OpenOrder(string id, string status) => new
    {
        id,
        client_order_id = $"client-{id}",
        symbol = "SPY",
        side = "buy",
        type = "limit",
        qty = "10",
        filled_qty = "0",
        limit_price = "100",
        status,
        created_at = "2024-01-15T10:00:00Z"
    };
}
