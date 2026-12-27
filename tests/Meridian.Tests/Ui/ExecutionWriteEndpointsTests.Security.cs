using System.Net;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Tenancy;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Tests.TestHelpers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class ExecutionWriteEndpointsTests
{
    [Fact]
    public async Task OrderReads_BeforeBrokerAcknowledgement_StayWithinTheAuthorizedBook()
    {
        var fixture = new RetainedPositionFixture();
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns(Array.Empty<OrderState>());
        manager.GetCompletedOrders(Arg.Any<int>()).Returns(Array.Empty<OrderState>());
        var otherAccount = Guid.NewGuid();
        await using var app = await CreateAppAsync(services =>
        {
            fixture.Register(services);
            services.AddSingleton(manager);
        }, allowedAccountScopes: [fixture.FundAccountId, otherAccount]);
        await fixture.SynchronizeAndReadAsync(app);

        var pending = CreateOrderState("unowned", "AAPL", 1m) with { Status = OrderStatus.PendingNew };
        var owned = pending with { OrderId = "owned", FundAccountId = fixture.FundAccountId };
        var foreign = pending with { OrderId = "foreign", FundAccountId = otherAccount };
        manager.GetOpenOrders().Returns([owned, pending, foreign]);
        manager.GetOrder("unowned").Returns(pending);
        manager.GetOrder("foreign").Returns(foreign);
        manager.GetOrder("owned").Returns(owned);
        using var client = app.GetTestClient();
        const string path = "/api/execution/orders";
        using var response = await client.GetAsync(path);
        (await ReadAsync<OrderState[]>(response)).Select(order => order.OrderId).Should().Equal("owned");
        using var detail = await client.GetAsync(path + "/owned");
        detail.StatusCode.Should().Be(HttpStatusCode.OK);
        using var orphan = await client.GetAsync(path + "/unowned");
        orphan.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var other = await client.GetAsync(path + "/foreign");
        other.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OrderReads_UseTheSameAccountScopeEvenWithoutAnIntent()
    {
        var owner = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var paper = CreateOrderState("paper", "AAPL", 1m);
        OrderState[] orders =
        [
            paper,
            paper with { OrderId = "mine", FundAccountId = owner },
            paper with { OrderId = "foreign", FundAccountId = foreign },
            paper with { OrderId = "missing", FundAccountId = Guid.Empty },
            paper with { OrderId = "intent", IntentId = Guid.NewGuid() },
            paper with { OrderId = "broker", BrokerAccountId = "unbound" },
            paper with { OrderId = "unverified", FundAccountId = missing, BrokerAccountId = "broker-1" },
            paper with { OrderId = "verified", FundAccountId = owner, BrokerAccountId = "broker-2" }
        ];
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns(orders);
        foreach (var order in orders)
            manager.GetOrder(order.OrderId).Returns(order);

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(manager);
            services.AddSingleton<IAccountQueryService>(new StubAccountQueryService(owner));
        }, allowedAccountScopes: [owner, missing, Guid.Empty]);
        using var client = app.GetTestClient();
        const string path = "/api/execution/orders";
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var visible = await ReadAsync<OrderState[]>(response);
        visible.Select(order => order.OrderId).Should().Equal("paper", "mine", "verified");
        foreach (var order in orders)
        {
            using var detail = await client.GetAsync($"{path}/{order.OrderId}");
            detail.StatusCode.Should().Be(order.OrderId is "paper" or "mine" or "verified"
                ? HttpStatusCode.OK : HttpStatusCode.NotFound, order.OrderId);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OrderReads_RequireVisibleOwningFundDespiteAccountGrant(bool admin, bool reverse)
    {
        var owned = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var visibleFund = Guid.NewGuid();
        var accounts = Substitute.For<IAccountQueryService>();
        foreach (var account in new[] { owned, foreign })
        {
            var summary = await new StubAccountQueryService(account).GetAccountAsync(account);
            accounts.GetAccountAsync(account, Arg.Any<CancellationToken>())
                .Returns(summary! with { FundId = account == owned ? visibleFund : Guid.NewGuid() });
        }

        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        registry.IsAccessibleAsync(visibleFund.ToString("D"), "execution-test-tenant", "execution-test-company",
            Arg.Any<CancellationToken>()).Returns(true);

        var first = CreateOrderState("owned", "AAPL", 1m) with { FundAccountId = owned, BrokerAccountId = "broker-1" };
        var second = first with { OrderId = "foreign", FundAccountId = foreign, BrokerAccountId = "broker-2" };
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns(reverse ? new[] { second, first } : new[] { first, second });
        manager.GetOrder("owned").Returns(first);
        manager.GetOrder("foreign").Returns(second);

        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(manager);
            services.AddSingleton(accounts);
            services.AddSingleton(registry);
        }, currentUserPermissions: admin ? UserPermission.ViewTrades | UserPermission.AdminMaintenance : UserPermission.ViewTrades,
            allowedAccountScopes: [owned, foreign]);
        using var client = app.GetTestClient();
        const string path = "/api/execution/orders";
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var visible = await ReadAsync<OrderState[]>(response);
        visible.Select(order => order.OrderId).Should().Equal("owned");
        using var authorized = await client.GetAsync($"{path}/owned");
        using var withheld = await client.GetAsync($"{path}/foreign");
        authorized.StatusCode.Should().Be(HttpStatusCode.OK);
        withheld.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await registry.DidNotReceive().BindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(UiApiRoutes.ExecutionPositionActionClose, 0)]
    [InlineData(UiApiRoutes.ExecutionPositionActionClose, -1)]
    [InlineData(UiApiRoutes.ExecutionPositionActionClose, 1)]
    [InlineData(UiApiRoutes.ExecutionPositionActionUpsize, 0)]
    [InlineData(UiApiRoutes.ExecutionPositionActionUpsize, -1)]
    [InlineData(UiApiRoutes.ExecutionPositionActionUpsize, 1)]
    public async Task PositionAction_RequiresAuthenticatedActorBeforeQuantityValidation(string path, int quantity)
    {
        var manager = Substitute.For<IOrderManager>();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterMinimalOms(services, new ExecutionPosition("AAPL", 5, 180m, 10m, 0m));
            services.AddSingleton(manager);
        }, currentUser: null);

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Meridian-Actor", "untrusted-caller");
        var response = await client.PostAsync(path, JsonContent(new ExecutionPositionActionRequest("AAPL", Quantity: quantity)));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await manager.DidNotReceive().PlaceOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(UiApiRoutes.ExecutionPositionActionClose, 0)]
    [InlineData(UiApiRoutes.ExecutionPositionActionClose, -1)]
    [InlineData(UiApiRoutes.ExecutionPositionActionUpsize, 0)]
    [InlineData(UiApiRoutes.ExecutionPositionActionUpsize, -1)]
    public async Task PositionAction_AuthenticatedNonpositiveQuantityRemainsRejectedWithoutDispatch(string path, int quantity)
    {
        var manager = Substitute.For<IOrderManager>();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterMinimalOms(services, new ExecutionPosition("AAPL", 5, 180m, 10m, 0m));
            services.AddSingleton(manager);
        });

        var response = await app.GetTestClient().PostAsync(path,
            JsonContent(new ExecutionPositionActionRequest("AAPL", Quantity: quantity)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var result = await ReadActionResultAsync(response);
        result.Status.Should().Be("Rejected");
        result.Message.Should().Contain("positive quantity");
        await manager.DidNotReceive().PlaceOrderAsync(Arg.Any<OrderRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelOrder_LogsOnlyGeneratedCorrelationWhilePreservingOperatorResult(bool success)
    {
        const string orderId = "private-order-marker";
        const string rejection = "private-broker-marker\r\nFORGED operational event\u0085NEXT\u2028LINE\u2029END";
        var manager = Substitute.For<IOrderManager>();
        manager.CancelOrderAsync(orderId, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new OrderResult
        {
            Success = success,
            OrderId = orderId,
            ErrorMessage = rejection
        }));
        var logger = new RecordingLogger<ExecutionWriteEndpointsTests>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(manager);
            services.AddLogging(logging => logging.AddProvider(new EndpointActionLoggerProvider(logger)));
        });

        var response = await app.GetTestClient().PostAsync($"/api/execution/orders/{orderId}/cancel", null);

        response.StatusCode.Should().Be(success ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        var result = await ReadActionResultAsync(response);
        result.Message.Should().Be(success ? $"Order {orderId} cancelled." : rejection);
        var entry = logger.Entries.Should().ContainSingle().Which;
        entry.LogLevel.Should().Be(success ? LogLevel.Information : LogLevel.Warning);
        entry.Message.Should().Be($"Trading action {result.ActionId}: cancel order — {(success ? "succeeded" : "rejected")}");
        entry.Message.Should().NotContain(orderId).And.NotContain("private-broker-marker").And.NotContain("FORGED");
        entry.Message.IndexOfAny(['\r', '\n', '\u0085', '\u2028', '\u2029']).Should().Be(-1);
        entry.Exception.Should().BeNull();
        await manager.Received(1).CancelOrderAsync(orderId, Arg.Any<CancellationToken>());
    }

    private sealed class EndpointActionLoggerProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName)
            => categoryName == "Meridian.Ui.Shared.Endpoints.ExecutionEndpoints" ? logger : NullLogger.Instance;

        public void Dispose() { }
    }
}
