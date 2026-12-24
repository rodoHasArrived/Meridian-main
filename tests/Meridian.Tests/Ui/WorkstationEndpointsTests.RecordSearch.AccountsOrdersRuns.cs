using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task RecordSearch_AccountsAndOrdersStayInsideGrantsAndCompany()
    {
        var visible = SearchAccount("Synthetic visible");
        var denied = SearchAccount("Synthetic denied");
        var foreign = SearchAccount("Synthetic foreign");
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(SearchAccounts(visible, denied, foreign));
            services.AddSingleton(SearchGrants(UserPermission.ViewTrades, visible.AccountId, foreign.AccountId));
            services.AddSingleton(SearchOwnership(foreign, visible, denied));
            services.AddSingleton(SearchOrderBook(
                [SearchOrder("order-visible", visible.AccountId), SearchOrder("order-denied", denied.AccountId),
                 SearchOrder("order-foreign", foreign.AccountId), SearchOrder("order-unowned", null)], []));
        }, currentUserPermissions: UserPermission.ViewTrades);
        var client = app.GetTestClient();

        var account = (await SearchRecordsAsync(client, "synthetic")).Items.Should().ContainSingle().Subject;
        account.RecordType.Should().Be("Account");
        account.RecordId.Should().Be(visible.AccountId.ToString("D"));
        account.Href.Should().Be($"/portfolio?recordScope=1&fundAccountId={visible.AccountId:D}");

        var order = (await SearchRecordsAsync(client, "order-")).Items.Should().ContainSingle().Subject;
        order.RecordType.Should().Be("Order");
        order.RecordId.Should().Be("order-visible");
        order.Label.Should().Be("Buy QQQ");
        order.Scope.Should().Be(visible.DisplayName);
        order.Href.Should().Be($"/trading/orders?recordScope=1&fundAccountId={visible.AccountId:D}&orderId=order-visible");
    }

    [Fact]
    public async Task RecordSearch_OrdersWithOneSymbolLeaveRoomForOtherRecordsAndListNewestFirst()
    {
        var account = SearchAccount("Busy account");
        var open = Enumerable.Range(1, 9).Select(day => SearchOrder($"o-{day}", account.AccountId) with
        {
            CreatedAt = new DateTimeOffset(2026, 6, day, 0, 0, 0, TimeSpan.Zero)
        }).ToArray();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(SearchAccounts(account));
            services.AddSingleton(SearchGrants(UserPermission.ViewTrades, account.AccountId));
            // A partly filled order is both open and recently filled; it is one record.
            services.AddSingleton(SearchOrderBook(open, [open[8] with { FilledQuantity = 1m }]));
        }, currentUserPermissions: UserPermission.ViewTrades);

        var result = await SearchRecordsAsync(app.GetTestClient(), "qqq");
        result.Items.Select(static hit => hit.RecordId).Should().BeEquivalentTo(["o-9", "o-8", "o-7", "o-6"]);
    }

    [Fact]
    public async Task RecordSearch_AccountReaderWithoutTradingAccessOpensClose()
    {
        var account = SearchAccount("Synthetic lending");
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(SearchAccounts(account));
            services.AddSingleton(SearchGrants(UserPermission.ViewDirectLending, account.AccountId));
        }, currentUserPermissions: UserPermission.ViewDirectLending);

        (await SearchRecordsAsync(app.GetTestClient(), "synthetic")).Items.Should().ContainSingle()
            .Which.Href.Should().Be($"/accounting/close?recordScope=1&fundAccountId={account.AccountId:D}");
    }

    [Fact]
    public async Task RecordSearch_StrategyRunsNeedPermissionAndMatchingCompany()
    {
        async Task<WorkstationRecordSearchResult> SearchAs(UserPermission permission)
        {
            await using var app = await CreateAppAsync(RegisterRunReadServices, currentUserPermissions: permission);
            var store = app.Services.GetRequiredService<IStrategyRepository>();
            await store.RecordRunAsync(SearchRun("run-own", "tenant-test"));
            await store.RecordRunAsync(SearchRun("run-foreign", "other-company"));
            return await SearchRecordsAsync(app.GetTestClient(), "run-");
        }

        var run = (await SearchAs(UserPermission.ViewStrategies)).Items.Should().ContainSingle().Subject;
        run.RecordType.Should().Be("Strategy run");
        run.RecordId.Should().Be("run-own");
        run.Label.Should().Be("Synthetic momentum");
        run.Href.Should().Be("/strategy/run-ledger?recordScope=1&runId=run-own");

        (await SearchAs(UserPermission.ViewTrades)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task RecordSearch_FailedOrderReadIsDisclosedAndKeepsOtherRecords()
    {
        // Every other source is readable, so only the order read can make the result partial.
        using var root = new SearchProjectionDirectory();
        var account = SearchAccount("Synthetic visible");
        await root.SeedAsync(account, "HELD", "held-1");
        var orders = Substitute.For<IOrderManager>();
        var failing = true;
        orders.GetOpenOrders().Returns(_ => failing ? throw new InvalidOperationException("synthetic outage") : (IReadOnlyList<OrderState>)[]);
        orders.GetCompletedOrders(Arg.Any<int>()).Returns(Array.Empty<OrderState>());
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(SearchAccounts(account));
            services.AddSingleton(SearchGrants(UserPermission.ViewTrades, account.AccountId));
            services.AddSingleton(orders);
            services.AddSingleton(sp => new BrokeragePortfolioSyncService(
                new BrokeragePortfolioSyncOptions(root.Path, TimeSpan.FromMinutes(10), "fixture"),
                [], [], [], sp, NullLogger<BrokeragePortfolioSyncService>.Instance));
        }, currentUserPermissions: UserPermission.ViewTrades);

        var result = await SearchRecordsAsync(app.GetTestClient(), "synthetic");
        result.IsPartial.Should().BeTrue();
        result.Items.Should().ContainSingle().Which.RecordType.Should().Be("Account");

        failing = false;
        (await SearchRecordsAsync(app.GetTestClient(), "synthetic")).IsPartial.Should().BeFalse();
    }

    private static IFundProfileTenancyRegistry SearchOwnership(AccountSummaryDto foreign, params AccountSummaryDto[] owned)
    {
        var registry = Substitute.For<IFundProfileTenancyRegistry>();
        foreach (var account in owned.Append(foreign))
        {
            var fund = account.FundId!.Value.ToString("D");
            registry.ResolveAsync(fund, Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(fund, "tenant-test", ReferenceEquals(account, foreign) ? "other-company" : "tenant-test"));
        }

        return registry;
    }

    private static IOrderManager SearchOrderBook(IReadOnlyList<OrderState> open, IReadOnlyList<OrderState> completed)
    {
        var orders = Substitute.For<IOrderManager>();
        orders.GetOpenOrders().Returns(open);
        orders.GetCompletedOrders(Arg.Any<int>()).Returns(completed);
        return orders;
    }

    private static OrderState SearchOrder(string id, Guid? accountId) => new()
    {
        OrderId = id,
        Symbol = "QQQ",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = 10m,
        Status = OrderStatus.Accepted,
        CreatedAt = new DateTimeOffset(2026, 6, 30, 0, 0, 0, TimeSpan.Zero),
        FundAccountId = accountId
    };

    private static StrategyRunEntry SearchRun(string id, string company) => StrategyRunEntry.Start(
        "synthetic-momentum", "Synthetic momentum", RunType.Backtest, id,
        parameterSet: new Dictionary<string, string>
        {
            ["workstationTenantId"] = "tenant-test",
            ["workstationCompanyId"] = company
        });
}
