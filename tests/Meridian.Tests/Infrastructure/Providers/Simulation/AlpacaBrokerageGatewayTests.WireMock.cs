using FluentAssertions;
using System.Text.Json.Nodes;
using Meridian.Execution.Sdk;
using Meridian.Tests.Infrastructure.Providers.Simulation;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaBrokerageGatewayTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("not-a-number", null)]
    [InlineData("0", "0")]
    [InlineData("-125", "125")]
    public async Task WireMock_MissingCash_DoesNotBecomeZeroMarginDebit(string? cash, string? expectedDebit)
    {
        var world = new SyntheticBrokerageWorld();
        var payload = JsonNode.Parse(world.AccountJson())!.AsObject();
        if (cash is null)
            payload.Remove("cash");
        else
            payload["cash"] = cash;
        var positions = "[]";
        if (cash == "0")
        {
            payload["equity"] = "0";
            payload["buying_power"] = "0";
        }
        else if (cash == "-125")
        {
            // The margin book holds four USD100 shares, financed by USD275 owner equity
            // and USD125 debit. This is not the cash-only purchase world's opening account.
            payload["equity"] = "275";
            payload["long_market_value"] = "400";
            payload["buying_power"] = "0";
            payload["multiplier"] = "2";
            positions = world.PositionsJson();
        }
        using var sim = new ProviderSimulation(new("alpaca-margin-availability-" + (expectedDebit ?? "missing"), 1,
            "paper-api.alpaca.markets", [
            new("GET", "/v2/account", 200, payload.ToJsonString()),
            new("GET", "/v2/positions", 200, positions)
        ], ClockUtc: SyntheticBrokerageWorld.ObservedAt));
        using var handler = sim.CreateHandler();
        await using var gateway = CreateSut(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await ((IBrokeragePortfolioSync)gateway).GetPortfolioSnapshotAsync(world.AccountId, deadline.Token);
        if (expectedDebit is null)
        {
            result.IsComplete.Should().BeFalse();
            result.AccountSnapshot!.MarginLoan.Should().BeNull();
            result.Balance.MarginBalance.Should().BeNull();
            result.CompletenessIssues.Should().Contain(issue => issue.Contains("account cash", StringComparison.Ordinal));
        }
        else
        {
            var debit = decimal.Parse(expectedDebit, System.Globalization.CultureInfo.InvariantCulture);
            result.IsComplete.Should().BeTrue();
            result.AccountSnapshot!.MarginLoan.Should().Be(debit);
            result.Balance.MarginBalance.Should().Be(debit);
            if (cash == "0")
            {
                result.Positions.Should().BeEmpty();
                result.Balance.Cash.Should().Be(0m);
                result.Balance.Equity.Should().Be(0m);
                result.AccountSnapshot.Cash.Should().Be(0m);
                result.AccountSnapshot.Equity.Should().Be(0m);
                result.AccountSnapshot.LongMarketValue.Should().Be(0m);
            }
            else
            {
                result.Positions.Should().ContainSingle().Which.MarketValue.Should().Be(400m);
                result.Balance.Cash.Should().Be(-125m);
                result.Balance.Equity.Should().Be(275m);
                result.AccountSnapshot.Cash.Should().Be(-125m);
                result.AccountSnapshot.Equity.Should().Be(275m);
                result.AccountSnapshot.LongMarketValue.Should().Be(400m);
                result.AccountSnapshot.Multiplier.Should().Be(2m);
                (result.Balance.Cash + result.Positions.Sum(position => position.MarketValue))
                    .Should().Be(275m, "USD400 assets less USD125 financing leaves USD275 owner equity");
            }
        }
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(408)]
    [InlineData(503)]
    [InlineData(422)]
    public async Task WireMock_UncertainAcceptedOrder_RecoversExactIdentityWithoutAnotherSubmission(int status)
    {
        var world = new SyntheticBrokerageWorld();
        using var sim = new ProviderSimulation(new("alpaca-uncertain-submission-" + status, 1,
            "paper-api.alpaca.markets", [
            new("GET", "/v2/account", 200, world.AccountJson()),
            new("POST", "/v2/orders", status, status == 200 ? world.OrderJson("accepted") : "{}", RequestJsonSubset:
                """{"symbol":"ZZSYN1","qty":"10","client_order_id":"synthetic-client-001"}""",
                Fault: status == 200 ? SimulationTransportFault.TimeoutAfterResponse : SimulationTransportFault.None),
            new("GET", "/v2/orders:by_client_order_id", 200, world.OrderJson(),
                "client_order_id", world.ClientOrderId),
            new("GET", "/v2/account", 200, world.AccountJson(afterFill: true)),
            new("GET", "/v2/positions", 200, world.PositionsJson())
        ], ClockUtc: SyntheticBrokerageWorld.ObservedAt));
        using var handler = sim.CreateHandler();
        await using var gateway = CreateSut(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await gateway.ConnectAsync(deadline.Token);
        var submit = () => gateway.SubmitOrderAsync(new OrderRequest
        {
            Symbol = world.Symbol,
            ClientOrderId = world.ClientOrderId,
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            LimitPrice = 100m,
            Quantity = 10m
        }, deadline.Token);
        if (status == 200)
        {
            await submit.Should().ThrowAsync<OperationCanceledException>();
            deadline.IsCancellationRequested.Should().BeFalse("the provider timeout is distinct from caller cancellation");
        }
        else
            await submit.Should().ThrowAsync<HttpRequestException>().WithMessage("*uncertain*");

        var recovered = await ((IBrokerageOrderRecoveryGateway)gateway)
            .GetOrderForRecoveryAsync(world.ClientOrderId, deadline.Token);
        recovered.Should().NotBeNull();
        recovered!.ClientOrderId.Should().Be(world.ClientOrderId);
        recovered.GatewayOrderId.Should().Be(world.BrokerOrderId);
        recovered.FilledQuantity.Should().Be(4m);
        recovered.FillPrice.Should().Be(100m);
        var snapshot = await ((IBrokeragePortfolioSync)gateway).GetPortfolioSnapshotAsync(world.AccountId, deadline.Token);
        snapshot.IsComplete.Should().BeTrue();
        snapshot.Balance.Cash.Should().Be(600m, "four shares cost 400 USD out of 1,000 USD");
        snapshot.Balance.Equity.Should().Be(1_000m);
        snapshot.Positions.Should().ContainSingle().Which.Quantity.Should().Be(4m);
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Fact]
    public async Task WireMock_RecoveryWithWrongClientIdentity_RefusesUnrelatedOrder()
    {
        var world = new SyntheticBrokerageWorld();
        using var sim = new ProviderSimulation(new("alpaca-recovery-identity", 1, "paper-api.alpaca.markets", [
            new("GET", "/v2/account", 200, world.AccountJson()),
            new("GET", "/v2/orders:by_client_order_id", 200, world.OrderJson(clientOrderId: "other-synthetic-client"),
                "client_order_id", world.ClientOrderId)
        ], ClockUtc: SyntheticBrokerageWorld.ObservedAt));
        using var handler = sim.CreateHandler();
        await using var gateway = CreateSut(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await gateway.ConnectAsync(deadline.Token);
        var recover = () => ((IBrokerageOrderRecoveryGateway)gateway).GetOrderForRecoveryAsync(world.ClientOrderId, deadline.Token);
        await recover.Should().ThrowAsync<InvalidDataException>().WithMessage("*client identity*");
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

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
            Symbol = symbol,
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 10m,
            ClientOrderId = client,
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
