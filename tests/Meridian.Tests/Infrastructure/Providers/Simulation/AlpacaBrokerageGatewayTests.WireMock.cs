using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Tests.Infrastructure.Providers.Simulation;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaBrokerageGatewayTests
{
    [Fact]
    public async Task WireMock_RealGateway_OrderCancelRetainsCumulativeFill_AndBondPosition()
    {
        const string symbol = "ZZSYN1";
        const string order = "synthetic-order-001";
        const string client = "synthetic-client-001";
        using var account = BuildAccountResponse();
        using var accepted = BuildOrderResponse(order, "accepted", symbol, client, qty: "10");
        using var partial = BuildOrderResponse(order, "partially_filled", symbol, client, qty: "10", filledQty: "4", filledAvgPrice: "100");
        using var canceled = BuildOrderResponse(order, "canceled", symbol, client, qty: "10", filledQty: "4", filledAvgPrice: "100");
        using var sim = new ProviderSimulation(new("alpaca-brokerage-lifecycle", 1, "paper-api.alpaca.markets", [
            new("GET", "/v2/account", 200, await account.ReadAsStringAsync(), HeaderName: "APCA-API-KEY-ID", HeaderValue: "test-key"),
            new("POST", "/v2/orders", 200, await accepted.ReadAsStringAsync(), RequestJsonSubset: """{"symbol":"ZZSYN1","qty":"10","side":"buy","client_order_id":"synthetic-client-001"}"""),
            new("GET", "/v2/orders:by_client_order_id", 200, await partial.ReadAsStringAsync(), "client_order_id", client),
            new("DELETE", "/v2/orders/" + order, 204, ""),
            new("GET", "/v2/orders/" + order, 200, await canceled.ReadAsStringAsync()),
            new("GET", "/v2/positions", 200, """[{"symbol":"ZZSYN-BOND-6","qty":"10","avg_entry_price":"98.50","current_price":"99.25","market_value":"992.50","unrealized_pl":"7.50","asset_class":"us_treasury","accrued_interest":"1.25"}]""")
        ]));
        using var handler = sim.CreateHandler();
        await using var gateway = CreateSut(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await gateway.ConnectAsync(deadline.Token);
        var submitted = await gateway.SubmitOrderAsync(new OrderRequest
        {
            Symbol = symbol, Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 10m, ClientOrderId = client,
        }, deadline.Token);
        submitted.OrderStatus.Should().Be(OrderStatus.Accepted);
        var report = await ((IExplicitOrderCancellationGateway)gateway).CancelOrderAsync(
            new OrderCancellationIdentifier(client, OrderCancellationIdentifierKind.ClientOrderId), deadline.Token);
        report.OrderStatus.Should().Be(OrderStatus.Cancelled);
        report.FilledQuantity.Should().Be(4m);
        report.FillPrice.Should().Be(100m);
        var position = (await gateway.GetPositionsAsync(deadline.Token)).Should().ContainSingle().Subject;
        position.AssetClass.Should().Be("us_treasury");
        position.MarketValue.Should().Be(992.50m);
        position.AccruedInterest.Should().Be(1.25m);
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }
}
