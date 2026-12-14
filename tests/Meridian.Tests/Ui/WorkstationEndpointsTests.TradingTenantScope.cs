using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Sdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    [Fact]
    public async Task MapWorkstationEndpoints_TradingIntegration_ShouldPreferOwnedScopedCoveredCallPaperTarget()
    {
        await using var app = await CreateAppAsync(
            RegisterRunReadServices,
            currentUserCompanyId: "company-a",
            currentUserTenantId: "tenant-a", currentUserPermissions: UserPermission.ViewTrades);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var startedAt = new DateTimeOffset(2026, 8, 3, 12, 0, 0, TimeSpan.Zero);

        await store.RecordRunAsync(BuildTradingScopedRun(
            "owned-covered-call-paper",
            "covered-call-overwrite:owned",
            startedAt,
            "tenant-a",
            "company-a"));
        await store.RecordRunAsync(BuildTradingScopedRun(
            "foreign-covered-call-paper",
            "covered-call-overwrite:foreign",
            startedAt.AddMinutes(20),
            "tenant-b",
            "company-b"));
        await store.RecordRunAsync(BuildRun(
            "newer-legacy-paper",
            "legacy-paper-strategy",
            "Legacy Paper Strategy",
            RunType.Paper,
            startedAt.AddMinutes(30)));

        var client = app.GetTestClient();
        var tradingResponse = await client.GetAsync(UiApiRoutes.WorkstationTrading);
        tradingResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var trading = await tradingResponse.Content
            .ReadFromJsonAsync<WorkstationTradingPayload>(ServerJsonOptions);

        trading.Should().NotBeNull();
        trading!.DrillIn.Should().NotBeNull();
        trading.DrillIn!.EquityCurve.Should().Contain("owned-covered-call-paper");
        trading.DrillIn.EquityCurve.Should().NotContain("foreign-covered-call-paper");
        trading.DrillIn.EquityCurve.Should().NotContain("newer-legacy-paper");
        trading.Readiness.SnapshotVersion.Split('|')[0]
            .Should().Be("owned-covered-call-paper");

        var readiness = await client.GetFromJsonAsync<TradingOperatorReadinessDto>(
            UiApiRoutes.WorkstationTradingReadiness,
            ServerJsonOptions);
        readiness.Should().NotBeNull();
        readiness!.SnapshotVersion.Split('|')[0]
            .Should().Be("owned-covered-call-paper");
    }

    [Fact]
    public async Task MapWorkstationEndpoints_TradingIntegration_ShouldRejectMissingCompanyScope()
    {
        await using var app = await CreateAppAsync(
            RegisterRunReadServices,
            currentUserCompanyId: null,
            currentUserTenantId: "tenant-a");
        var client = app.GetTestClient();

        (await client.GetAsync(UiApiRoutes.WorkstationTrading))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(UiApiRoutes.WorkstationTradingReadiness))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(UiApiRoutes.WorkstationOperatorInbox))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Trading_UsesTheAuthorizedAccountForOrdersFillsCountsAndLinkedRuns_WithoutAssumingFlatPositions()
    {
        var account = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var other = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var oms = Substitute.For<Sdk.IOrderManager>();
        var selected = TradingScopeOrder("selected", account);
        var foreign = TradingScopeOrder("foreign", other);
        var shared = TradingScopeOrder("shared", null);
        oms.GetOpenOrders().Returns(new[] { selected, foreign, shared });
        var completed = Enumerable.Range(0, 20).Select(i => foreign with { OrderId = $"other-{i}" })
            .Append(shared).Append(selected).Select(order => order with { FilledQuantity = 1, Status = Sdk.OrderStatus.Filled }).ToArray();
        oms.GetCompletedOrders(Arg.Any<int>()).Returns(call => completed
            .Prepend(selected with { OrderId = "never-filled", Status = Sdk.OrderStatus.Rejected })
            .Take(call.Arg<int>()).ToArray());
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
            RegisterTradingAccountReads(services, account);
            services.AddSingleton(oms);
            services.AddSingleton<Meridian.Execution.Models.IPortfolioState>(new LiveMarkTestPortfolioState());
        }, currentUserPermissions: UserPermission.ViewTrades);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        await store.RecordRunAsync(BuildTradingScopedRun("wrong-account", "covered-call-overwrite:foreign",
            DateTimeOffset.UnixEpoch, "tenant-test", "tenant-test") with
        { FundAccountId = other });
        using var client = app.GetTestClient();
        var query = $"?fundAccountId={account:D}";

        var trading = await client.GetFromJsonAsync<WorkstationTradingPayload>(UiApiRoutes.WorkstationTrading + query, ServerJsonOptions);
        trading!.FundAccountId.Should().Be(account);
        trading.PositionsAvailable.Should().BeFalse("the host's unscoped book cannot verify an account balance");
        trading.Positions.Should().BeEmpty();
        trading.OrdersAvailable.Should().BeTrue();
        trading.OpenOrders.Should().ContainSingle().Which.OrderId.Should().Be("selected");
        trading.Fills.Should().ContainSingle().Which.OrderId.Should().Be("selected");
        trading.Metrics.Single(m => m.Id == "trading-open-orders").Value.Should().Be("1");
        trading.DrillIn.Should().BeNull();
        trading.Readiness.Promotion.Should().BeNull();
        trading.Readiness.ReportPack!.RelatedRunIds.Should().BeEmpty();
        trading.Readiness.ReportPack.Status.Should().Be(TradingAcceptanceGateStatusDto.ReviewRequired);
        trading.Readiness.WorkItems.Should().NotContain(item => item.RunId == "wrong-account");
        trading.Readiness.SnapshotVersion.Should().NotContain("wrong-account");
        var readiness = await client.GetStringAsync(UiApiRoutes.WorkstationTradingReadiness + query);
        readiness.Should().NotContain("wrong-account");
        var counts = await client.GetFromJsonAsync<WorkstationCrossScreenCountsDto>(UiApiRoutes.WorkstationCrossScreenCounts + query, ServerJsonOptions);
        counts!.OpenOrders!.Count.Should().Be(1);

        var unscoped = await client.GetFromJsonAsync<WorkstationTradingPayload>(UiApiRoutes.WorkstationTrading, ServerJsonOptions);
        unscoped!.FundAccountId.Should().BeNull();
        unscoped.DrillIn.Should().BeNull();
        unscoped.Readiness.SnapshotVersion.Should().NotContain("wrong-account");
        unscoped.OpenOrders.Select(o => o.OrderId).Should().BeEquivalentTo(new[] { "selected", "shared" });
        unscoped.Fills.Select(o => o.OrderId).Should().BeEquivalentTo(new[] { "selected", "shared" });
        var globalCounts = await client.GetFromJsonAsync<WorkstationCrossScreenCountsDto>(UiApiRoutes.WorkstationCrossScreenCounts, ServerJsonOptions);
        globalCounts!.OpenOrders!.Count.Should().Be(2);
    }

    [Theory]
    [InlineData("fundAccountId=")]
    [InlineData("fundAccountId=unknown")]
    [InlineData("fundAccountId=00000000-0000-0000-0000-000000000000")]
    [InlineData("fundAccountId=11111111-1111-1111-1111-111111111111&fundAccountId=22222222-2222-2222-2222-222222222222")]
    [InlineData("accountId=11111111-1111-1111-1111-111111111111")]
    public async Task Trading_InvalidAccountQuery_DoesNotFallBackToTheHostBook(string query)
    {
        var oms = Substitute.For<Sdk.IOrderManager>();
        await using var app = await CreateAppAsync(services => services.AddSingleton(oms), currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        foreach (var route in new[] { UiApiRoutes.WorkstationTrading, UiApiRoutes.WorkstationTradingReadiness,
            UiApiRoutes.WorkstationOperatorInbox, "/api/workstation/operator/triage" })
        {
            using var response = await client.GetAsync($"{route}?{query}");
            response.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
        }
        oms.DidNotReceive().GetOpenOrders();
        oms.DidNotReceive().GetCompletedOrders(Arg.Any<int>());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Trading_NonBrokerReads_EnforceTheAccountGrantAndExistence(bool grant, bool accountExists)
    {
        var account = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var oms = Substitute.For<Sdk.IOrderManager>();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(oms);
            services.AddSingleton<IScopedAuthorizationService>(new StubScopedAuthorizationService(account, grant));
            services.AddSingleton<IAccountQueryService>(new StubAccountQueryService(accountExists ? account : Guid.Empty));
        }, currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var query = $"?fundAccountId={account:D}";
        foreach (var route in new[] { UiApiRoutes.WorkstationTrading, UiApiRoutes.WorkstationTradingReadiness, UiApiRoutes.WorkstationOperatorInbox })
        {
            using var response = await client.GetAsync(route + query);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        var counts = await client.GetFromJsonAsync<WorkstationCrossScreenCountsDto>(UiApiRoutes.WorkstationCrossScreenCounts + query, ServerJsonOptions);
        counts!.OpenOrders.Should().BeNull();
        oms.DidNotReceive().GetOpenOrders();
        oms.DidNotReceive().GetCompletedOrders(Arg.Any<int>());
    }

    [Theory]
    [InlineData(true, "0")]
    [InlineData(false, "Unavailable")]
    public async Task Trading_VerifiedEmptyOrders_AreDistinctFromAMissingManager(bool available, string expected)
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<Meridian.Execution.Models.IPortfolioState>(new LiveMarkTestPortfolioState());
            if (available)
            {
                var oms = Substitute.For<Sdk.IOrderManager>();
                oms.GetOpenOrders().Returns(Array.Empty<Sdk.OrderState>());
                oms.GetCompletedOrders(Arg.Any<int>()).Returns(Array.Empty<Sdk.OrderState>());
                services.AddSingleton(oms);
            }
        }, currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var payload = await client.GetFromJsonAsync<WorkstationTradingPayload>(UiApiRoutes.WorkstationTrading, ServerJsonOptions);
        payload!.OrdersAvailable.Should().Be(available);
        payload.OpenOrders.Should().BeEmpty();
        payload.PositionsAvailable.Should().BeTrue();
        payload.Positions.Should().BeEmpty();
        payload.Metrics.Single(x => x.Id == "trading-open-orders").Value.Should().Be(expected);
        var counts = await client.GetFromJsonAsync<WorkstationCrossScreenCountsDto>(UiApiRoutes.WorkstationCrossScreenCounts, ServerJsonOptions);
        (counts!.OpenOrders?.Count).Should().Be(available ? 0 : null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Trading_IgnoresIncompleteOrOtherAccountExposure(bool differentAccount, bool complete)
    {
        var risk = Substitute.For<Meridian.Risk.IPortfolioExposureProvider>();
        risk.GetSnapshot().Returns(new Meridian.Risk.PortfolioExposureSnapshot(
            9_999m, 9_999m, 10_000m, new Dictionary<string, Meridian.Risk.SymbolExposure>(), DateTimeOffset.UnixEpoch)
        {
            IsComplete = complete,
            FundAccountId = differentAccount ? Guid.Parse("22222222-2222-2222-2222-222222222222") : null
        });
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(risk);
            services.AddSingleton<Meridian.Execution.Models.IPortfolioState>(new LiveMarkTestPortfolioState());
        }, currentUserPermissions: UserPermission.ViewTrades);
        using var client = app.GetTestClient();
        var payload = await client.GetFromJsonAsync<WorkstationTradingPayload>(UiApiRoutes.WorkstationTrading, ServerJsonOptions);
        payload!.Risk.GrossExposure.Should().Be("0 · Currency unavailable");
        payload.Risk.NetExposure.Should().Be("0 · Currency unavailable");
    }

    private static Sdk.OrderState TradingScopeOrder(string id, Guid? account) => new()
    {
        FundAccountId = account,
        OrderId = id,
        Symbol = "SYN",
        Quantity = 1,
        Type = Sdk.OrderType.Market,
        Side = Sdk.OrderSide.Buy,
        Status = Sdk.OrderStatus.Accepted,
        CreatedAt = DateTimeOffset.UnixEpoch
    };

    [Fact]
    public async Task MapWorkstationEndpoints_OperatorInbox_AppliesAccountBeforeRecentRunLimit()
    {
        var selected = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterRunReadServices(services);
            RegisterTradingAccountReads(services, selected, other);
        }, currentUserPermissions: UserPermission.ViewTrades | UserPermission.ViewStrategies);
        var store = app.Services.GetRequiredService<IStrategyRepository>();
        var started = new DateTimeOffset(2026, 3, 21, 16, 0, 0, TimeSpan.Zero);
        for (var index = 0; index <= 6; index++)
        {
            await store.RecordRunAsync(BuildContinuityRun($"inbox-account-{index}") with
            {
                FundAccountId = index == 0 ? selected : other,
                StartedAt = started.AddHours(index),
                EndedAt = started.AddHours(index).AddMinutes(30)
            });
        }

        var inbox = await app.GetTestClient().GetFromJsonAsync<OperatorInboxDto>(
            $"/api/workstation/operator/inbox?fundAccountId={selected}", ServerJsonOptions);
        inbox!.Items.Should().Contain(item => item.WorkItemId == "promotion-review-inbox-account-0");
        inbox.Items.Should().NotContain(item => item.RunId != null && item.RunId != "inbox-account-0");
    }

    private static void RegisterTradingAccountReads(IServiceCollection services, params Guid[] accountIds)
    {
        var grants = Substitute.For<IScopedAuthorizationService>();
        var accounts = Substitute.For<IAccountQueryService>();
        foreach (var accountId in accountIds)
        {
            accounts.GetAccountAsync(accountId, Arg.Any<CancellationToken>()).Returns(SearchAccount("Synthetic") with { AccountId = accountId });
            grants.AuthorizeAsync("ops-user", UserPermission.ViewTrades, AccessScopeKindDto.Account, accountId,
                Arg.Any<UserPermission>(), Arg.Any<CancellationToken>()).Returns(new ScopedAuthorizationDecisionDto(
                    true, "ops-user", UserPermission.ViewTrades, AccessScopeKindDto.Account, accountId, "Synthetic grant"));
        }
        grants.AuthorizeAsync("ops-user", UserPermission.ViewTrades, AccessScopeKindDto.Account,
            Arg.Is<Guid?>(id => !id.HasValue || !accountIds.Contains(id.Value)), Arg.Any<UserPermission>(), Arg.Any<CancellationToken>())
            .Returns(new ScopedAuthorizationDecisionDto(false, "ops-user", UserPermission.ViewTrades, AccessScopeKindDto.Account, null, "Denied"));
        services.AddSingleton(grants);
        services.AddSingleton(accounts);
    }

    private static StrategyRunEntry BuildTradingScopedRun(
        string runId,
        string strategyId,
        DateTimeOffset startedAt,
        string tenantId,
        string companyId)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["workstationTenantId"] = tenantId,
            ["workstationCompanyId"] = companyId
        };
        var run = BuildRun(
            runId,
            strategyId,
            "Scoped Covered Call",
            RunType.Paper,
            startedAt);
        return run with
        {
            ParameterSet = parameters,
            InputHashSha256 = StrategyRunEntry.ComputeInputHash(
                run.StrategyId,
                run.StrategyName,
                run.RunType,
                run.DatasetReference,
                run.FeedReference,
                run.Engine,
                parameters,
                run.ParentRunId,
                run.PortfolioId,
                run.LedgerReference,
                run.AuditReference,
                run.FundProfileId)
        };
    }
}
