using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Sdk;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class ExecutionWriteEndpointsTests
{
    private static readonly Guid TicketAccount = Guid.Parse("11111111-1111-4111-8111-111111111111");

    [Theory]
    [InlineData(OrderType.Market)]
    [InlineData(OrderType.Limit)]
    [InlineData(OrderType.StopMarket)]
    [InlineData(OrderType.StopLimit)]
    public async Task BrowserTicket_BindsTheSharedBrowserPayloadToTheAuthorizedCommand(OrderType type)
    {
        // The dashboard asserts its serialized body against this exact file. Post its JSON
        // directly so the .NET enum representation cannot mask a browser contract mismatch.
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "execution", "browser-order-requests.json");
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var ticket = fixture.RootElement.EnumerateArray().Single(row => row.GetProperty("type").GetString() == type.ToString());
        OrderSubmitCommand? forwarded = null;
        var manager = Substitute.For<IOrderManager>();
        manager.SubmitAsync(Arg.Do<OrderSubmitCommand>(cmd => forwarded = cmd), Arg.Any<CancellationToken>())
            .Returns(new OrderResult { Success = true, OrderId = "ticket-01" });
        await using var app = await CreateAppAsync(services => RegisterTicketServices(services, manager));
        var client = app.GetTestClient();

        using var terms = JsonDocument.Parse(await client.GetStringAsync("/api/execution/order-terms"));
        terms.RootElement.GetProperty("orderTypes").EnumerateArray().Select(value => value.GetString())
            .Should().Contain(type.ToString());
        var response = await client.PostAsync(UiApiRoutes.ExecutionOrderSubmit,
            new StringContent(ticket.GetRawText(), Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        forwarded.Should().NotBeNull();
        forwarded!.Authority.AccountGrant!.FundAccountId.Should().Be(TicketAccount);
        var order = forwarded.Order;
        order.FundAccountId.Should().Be(TicketAccount);
        order.ClientOrderId.Should().Be("ticket-01");
        order.Symbol.Should().Be("MSFT");
        order.Side.Should().Be(OrderSide.Buy);
        order.SessionIntent.Should().Be(OrderSessionIntent.RegularOnly);
        order.TimeInForce.Should().Be(TimeInForce.Day);
        order.Type.Should().Be(type);
        order.Quantity.Should().Be(10.125m);
        order.StopPrice.Should().Be(type is OrderType.StopMarket or OrderType.StopLimit ? 189.99m : null);
        order.LimitPrice.Should().Be(type is OrderType.Limit or OrderType.StopLimit ? 190.000000000000000001m : null);
        await manager.Received(1).SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>());
        await manager.DidNotReceive().PlaceOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("\"type\":\"Stop\",\"limitPrice\":10")]
    [InlineData("\"type\":\"Limit, StopMarket\",\"limitPrice\":10,\"stopPrice\":9")]
    [InlineData("\"type\":\"Market\",\"type\":\"Limit\",\"limitPrice\":1")]
    [InlineData("\"type\":\"Market\",\"limitPrice\":10")]
    [InlineData("\"type\":\"Market\",\"stopPrice\":10")]
    [InlineData("\"type\":\"Limit\"")]
    [InlineData("\"type\":\"Limit\",\"limitPrice\":0")]
    [InlineData("\"type\":\"Limit\",\"limitPrice\":10,\"stopPrice\":9")]
    [InlineData("\"type\":\"StopMarket\"")]
    [InlineData("\"type\":\"StopMarket\",\"limitPrice\":10,\"stopPrice\":9")]
    [InlineData("\"type\":\"StopMarket\",\"stopPrice\":-10")]
    [InlineData("\"type\":\"StopMarket\",\"stopPrice\":\"1,000\"")]
    [InlineData("\"type\":\"StopLimit\",\"limitPrice\":10")]
    [InlineData("\"type\":\"StopLimit\",\"stopPrice\":10")]
    [InlineData("\"type\":\"StopLimit\",\"limitPrice\":10,\"stopPrice\":null")]
    [InlineData("\"type\":\"Limit\",\"limitPrice\":\"190.00000000000000000000000000001\"")]
    [InlineData("\"type\":\"StopMarket\",\"stopPrice\":1.00000000000000000000000000001")]
    [InlineData("\"type\":\"Market\",\"metadata\":{\"note\":\"a\",\"Note\":\"b\"}")]
    // A decision price is a strategy run's own evidence. A ticket may not choose its cost baseline.
    [InlineData("\"type\":\"Market\",\"decisionReference\":{\"price\":90,\"observedAt\":\"2026-11-10T15:00:00Z\",\"source\":\"strategy-event:trade\"}")]
    // Nor may it claim that a strategy decided it.
    [InlineData("\"type\":\"Market\",\"strategyDecision\":{\"decisionId\":\"sd1-a\",\"runId\":\"run-1\",\"activationId\":\"8c6b0029-9422-4961-ad61-a0ab6cbb242d\",\"sequence\":1,\"trigger\":\"trade\",\"triggeredAt\":\"2026-11-10T15:00:00Z\"}")]
    // Nor that a strategy sized it.
    [InlineData("\"type\":\"Market\",\"sizingExplanation\":{\"rule\":\"FixedShares\",\"rawQuantity\":1,\"rounding\":\"none\",\"quantity\":1}")]
    [InlineData("\"type\":\"Market\"", "0")]
    [InlineData("\"type\":\"Market\"", "-1")]
    [InlineData("\"type\":\"Market\"", "\"NaN\"")]
    [InlineData("\"type\":\"Market\"", "\"0.00000000000000000000000000001\"")]
    public async Task BrowserTicket_RefusesInvalidOrAmbiguousFieldsBeforePreviewAndSubmission(string fields, string quantity = "1")
    {
        var manager = Substitute.For<IOrderManager>();
        var preview = Substitute.For<IOrderPreviewService>();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterTicketServices(services, manager);
            services.AddSingleton(preview);
        });
        var client = app.GetTestClient();
        var json = $$"""
            {"symbol":"MSFT","side":"Buy","fundAccountId":"{{TicketAccount}}","quantity":{{quantity}},{{fields}}}
            """;

        foreach (var route in new[] { "/api/execution/orders/preview", UiApiRoutes.ExecutionOrderSubmit })
        {
            var response = await client.PostAsync(route, new StringContent(json, Encoding.UTF8, "application/json"));
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the invalid ticket went to {0}", route);
        }
        await preview.DidNotReceive().PreviewAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
        await manager.DidNotReceive().SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserTicket_StopsRequireAnExplicitGatewayDeclaration(bool hasMarketOnlyDeclaration)
    {
        var gateway = Substitute.For<IExecutionGateway>();
        gateway.GatewayId.Returns("paper");
        var manager = Substitute.For<IOrderManager>();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterFundAccountScope(services, TicketAccount, isAllowed: true);
            services.AddSingleton(manager);
            services.AddSingleton(gateway);
            if (hasMarketOnlyDeclaration)
            {
                var view = Substitute.For<IOrderGateway>();
                view.Capabilities.Returns(new Meridian.Execution.Models.OrderGatewayCapabilities(
                    new HashSet<OrderType> { OrderType.Market },
                    new HashSet<TimeInForce> { TimeInForce.Day },
                    new HashSet<ExecutionMode> { ExecutionMode.Paper },
                    SupportsOrderModification: false,
                    SupportsPartialFills: false));
                services.AddSingleton(view);
            }
            else
            {
                // The generic adapter has an all-enum fallback, which is not a declaration.
                services.AddSingleton<IOrderGateway>(new OmsGovernedExecutionOrderGateway(gateway));
            }
        });
        var client = app.GetTestClient();

        (await client.GetAsync("/api/execution/order-terms")).StatusCode.Should().Be(
            hasMarketOnlyDeclaration ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
        var result = await client.PostAsync(UiApiRoutes.ExecutionOrderSubmit, JsonContent(new
        {
            symbol = "MSFT",
            side = "Sell",
            type = "StopMarket",
            stopPrice = "185",
            quantity = "1",
            fundAccountId = TicketAccount
        }));

        result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await manager.DidNotReceive().SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BrowserTicket_ValidStopLimitForUnauthorizedAccountNeverReachesTheOrderManager()
    {
        var manager = Substitute.For<IOrderManager>();
        await using var app = await CreateAppAsync(services => RegisterTicketServices(services, manager));
        var result = await app.GetTestClient().PostAsync(UiApiRoutes.ExecutionOrderSubmit, JsonContent(new
        {
            symbol = "MSFT",
            side = "Buy",
            type = "StopLimit",
            stopPrice = "189.99",
            limitPrice = "190",
            quantity = "10.125",
            fundAccountId = Guid.NewGuid()
        }));

        result.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await manager.DidNotReceive().SubmitAsync(Arg.Any<OrderSubmitCommand>(), Arg.Any<CancellationToken>());
    }

    private static void RegisterTicketServices(IServiceCollection services, IOrderManager manager)
    {
        RegisterFundAccountScope(services, TicketAccount, isAllowed: true);
        services.AddSingleton(manager);
        services.AddSingleton<IExecutionGateway, PaperTradingGateway>();
        services.AddSingleton<IOrderGateway>(sp => new OmsGovernedExecutionOrderGateway(sp.GetRequiredService<IExecutionGateway>()));
    }
}
