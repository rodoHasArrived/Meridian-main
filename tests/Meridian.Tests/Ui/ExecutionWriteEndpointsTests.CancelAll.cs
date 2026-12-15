using System.Net;
using FluentAssertions;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using ExecutionGateway = Meridian.Execution.PaperTradingGateway;

namespace Meridian.Tests.Ui;

public sealed partial class ExecutionWriteEndpointsTests
{
    private const UserPermission FullBookPermissions = UserPermission.ViewTrades | UserPermission.ManageOrders | UserPermission.AdminMaintenance;
    private const string SweepControlsPath = "/api/execution/controls";
    private const string SweepCommandPath = "/api/execution/orders/cancel-all";

    [Fact]
    public async Task CancelAllCapability_ReadShowsTheWholeTrackedBookWithoutDispatchOrBreakerChange()
    {
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns([
            CreateOrderState("ord-1", "AAPL", 1m),
            CreateOrderState("ord-2", "MSFT", 1m)
        ]);
        await using var app = await CreateAppAsync(services => RegisterSweepControls(services, manager), FullBookPermissions);

        var response = await app.GetTestClient().GetAsync(SweepControlsPath + "?symbol=AAPL");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var snapshot = await ReadAsync<ExecutionControlSnapshot>(response);
        snapshot.CircuitBreaker.IsOpen.Should().BeFalse();
        var preview = (await ReadAsync<ExecutionControlsResponse>(response)).CancelAll;
        preview.Eligible.Should().BeTrue();
        preview.ObservedAt.Should().NotBe(default);
        preview.Scope.Should().Be("ConfiguredOrderManager");
        preview.ScopeDescription.Should().Contain("other accounts and strategies");
        preview.VerificationLimit.Should().Contain("broker-only");
        preview.OpenOrderCount.Should().Be(2);
        preview.OrderIds.Should().Equal("ord-1", "ord-2");
        await manager.DidNotReceive().CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancelAllCapability_EmptyTrackedBookDoesNotPrecludeBrokerWork()
    {
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns(Array.Empty<OrderState>());
        manager.CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>())
            .Returns(KillSwitchSweepResult.From(1, 1, []) with { BrokerVerified = true });
        await using var app = await CreateAppAsync(services => RegisterSweepControls(services, manager), FullBookPermissions);
        var client = app.GetTestClient();

        var preview = (await ReadAsync<ExecutionControlsResponse>(await client.GetAsync(SweepControlsPath))).CancelAll;
        preview.Eligible.Should().BeTrue();
        preview.OpenOrderCount.Should().Be(0);
        var result = await ReadActionResultAsync(await client.PostAsync(SweepCommandPath, null));
        result.BrokerVerified.Should().BeTrue();
        result.Requested.Should().Be(1);
        result.Cancelled.Should().Be(1);
        result.StillWorking.Should().BeEmpty();
        var controls = await ReadAsync<ExecutionControlSnapshot>(await client.GetAsync(SweepControlsPath));
        controls.CircuitBreaker.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task CancelAllCapability_ReadOnlyCallerCannotDiscoverOrdersOrDispatch()
    {
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns([CreateOrderState("private", "MSFT", 1m)]);
        await using var app = await CreateAppAsync(services => RegisterSweepControls(services, manager),
            currentUserPermissions: UserPermission.ViewTrades);
        var client = app.GetTestClient();

        var preview = (await ReadAsync<ExecutionControlsResponse>(await client.GetAsync(SweepControlsPath))).CancelAll;
        preview.Eligible.Should().BeFalse();
        preview.OrderIds.Should().BeNull();
        preview.OpenOrderCount.Should().BeNull();
        (await client.PostAsync(SweepCommandPath, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        manager.DidNotReceive().GetOpenOrders();
        await manager.DidNotReceive().CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancelAllCapability_FixedPaperManagerAllowsTheBoundAccountOperator()
    {
        await using var gateway = new ExecutionGateway(NullLogger<ExecutionGateway>.Instance);
        await using var manager = ImpactEvidence.Manager(gateway, new PaperTradingPortfolio(100_000m));
        await using var app = await CreateAppAsync(services => RegisterSweepControls(services, manager),
            allowedAccountScopes: [ImpactEvidence.Account]);
        var client = app.GetTestClient();

        var preview = (await ReadAsync<ExecutionControlsResponse>(await client.GetAsync(SweepControlsPath))).CancelAll;
        preview.Eligible.Should().BeTrue();
        preview.ScopeDescription.Should().Contain(ImpactEvidence.Account.ToString("D")).And.NotContain("other accounts");
        var response = await client.PostAsync(SweepCommandPath, null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadActionResultAsync(response)).LocalBookOnly.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelAll_AccountGrantCannotAuthorizeOrdersArrivingAfterTheSnapshot(bool initiallyEmpty)
    {
        var account = Guid.NewGuid();
        var visible = CreateOrderState("mine", "AAPL", 1m) with { FundAccountId = account };
        var incoming = CreateOrderState("incoming", "MSFT", 1m) with { FundAccountId = Guid.NewGuid() };
        IReadOnlyList<OrderState> before = initiallyEmpty ? [] : [visible];
        var manager = Substitute.For<IOrderManager>();
        var book = before;
        manager.GetOpenOrders().Returns(_ =>
        {
            var snapshot = book;
            book = [.. book, incoming];
            return snapshot;
        });
        await using var app = await CreateAppAsync(services =>
        {
            RegisterSweepControls(services, manager);
            RegisterFundAccountScope(services, account, isAllowed: true);
        });
        var client = app.GetTestClient();

        (await client.PostAsync(SweepCommandPath, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        book.Should().Contain(incoming);
        await manager.DidNotReceive().CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
        book = before;
        var preview = (await ReadAsync<ExecutionControlsResponse>(await client.GetAsync(SweepControlsPath))).CancelAll;
        preview.Eligible.Should().BeFalse();
        preview.UnavailableReason.Should().Contain("entire configured order book");
        preview.OrderIds.Should().BeNull();
    }

    [Fact]
    public async Task CancelAll_GlobalGrantRevokedAfterPreviewBlocksTheCommand()
    {
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns(Array.Empty<OrderState>());
        var authorization = Substitute.For<IScopedAuthorizationService>();
        var allowed = true;
        authorization.AuthorizeAsync(Arg.Any<string>(), Arg.Any<UserPermission>(), AccessScopeKindDto.Global, null,
                Arg.Any<UserPermission>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ScopedAuthorizationDecisionDto(
                allowed, call.ArgAt<string>(0), call.ArgAt<UserPermission>(1), AccessScopeKindDto.Global, null, "Test global grant.")));
        await using var app = await CreateAppAsync(services =>
        {
            RegisterSweepControls(services, manager);
            services.AddSingleton(authorization);
        });
        var client = app.GetTestClient();
        var preview = (await ReadAsync<ExecutionControlsResponse>(await client.GetAsync(SweepControlsPath))).CancelAll;
        preview.Eligible.Should().BeTrue();
        allowed = false;
        (await client.PostAsync(SweepCommandPath, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await manager.DidNotReceive().CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancelAllCapability_DoesNotLimitTheSweepToAPreviouslyAuthorizedSubset()
    {
        var account = Guid.NewGuid();
        var authorized = CreateOrderState("mine", "AAPL", 1m) with { FundAccountId = account };
        var other = CreateOrderState("out-of-scope", "MSFT", 1m) with { FundAccountId = Guid.NewGuid() };
        var manager = Substitute.For<IOrderManager>();
        IReadOnlyList<OrderState> current = [authorized];
        manager.GetOpenOrders().Returns(_ => current);
        await using var app = await CreateAppAsync(services =>
        {
            RegisterSweepControls(services, manager);
            RegisterFundAccountScope(services, account, isAllowed: true);
        }, FullBookPermissions);
        var client = app.GetTestClient();

        var preview = (await ReadAsync<ExecutionControlsResponse>(await client.GetAsync(SweepControlsPath))).CancelAll;
        preview.Eligible.Should().BeTrue();
        current = [authorized, other];
        (await client.PostAsync(SweepCommandPath, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var refreshed = (await ReadAsync<ExecutionControlsResponse>(await client.GetAsync(SweepControlsPath))).CancelAll;
        refreshed.Eligible.Should().BeFalse();
        refreshed.OrderIds.Should().BeNull();
        refreshed.OpenOrderCount.Should().BeNull();
        await manager.DidNotReceive().CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancelAllCapability_EmptyBlotterCannotHideAnotherAccountsParkedApproval()
    {
        var account = Guid.NewGuid();
        var options = new RiskEscalationQueueOptions(
            Path.Combine(Path.GetTempPath(), "Meridian.Tests", $"escalations-{Guid.NewGuid():N}", "escalations.json"));
        await using var queue = new RiskEscalationQueueService(
            NullLogger<RiskEscalationQueueService>.Instance, options: options);
        var parked = queue.Park(new OrderRequest
        {
            Symbol = "MSFT",
            ClientOrderId = "parked",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 1m,
            LimitPrice = 10m,
            FundAccountId = account
        }, "above band");
        await using var gateway = new ExecutionGateway(NullLogger<ExecutionGateway>.Instance);
        await using var manager = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
            escalationQueue: queue);
        await manager.StartAsync();
        manager.GetOpenOrders().Should().BeEmpty();
        manager.GetPendingCancelAllTargets().Should().ContainSingle(order => order.FundAccountId == account);
        await using var app = await CreateAppAsync(services =>
        {
            RegisterSweepControls(services, manager);
            RegisterFundAccountScope(services, Guid.NewGuid(), isAllowed: false);
        }, FullBookPermissions);
        var client = app.GetTestClient();
        var preview = (await ReadAsync<ExecutionControlsResponse>(await client.GetAsync(SweepControlsPath))).CancelAll;
        preview.Eligible.Should().BeFalse();
        preview.OrderIds.Should().BeNull();
        (await client.PostAsync(SweepCommandPath, null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        queue.TryGet(parked.EscalationId)!.Status.Should().Be(parked.Status);
    }

    [Theory]
    [InlineData("fundAccountId=selected")]
    [InlineData("sessionId=morning")]
    public async Task CancelAll_RejectsApparentScopeSelectors(string selector)
    {
        var manager = Substitute.For<IOrderManager>();
        await using var app = await CreateAppAsync(services => services.AddSingleton(manager), FullBookPermissions);

        var response = await app.GetTestClient().PostAsync($"{SweepCommandPath}?{selector}", null);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await manager.DidNotReceive().CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("fundAccountId")]
    [InlineData("sessionId")]
    [InlineData(null)]
    public async Task CancelAll_BodyScopeSelector_RejectsBeforeManagerWideDispatch(string? selector)
    {
        var selected = Guid.NewGuid();
        var other = Guid.NewGuid();
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns([
            CreateOrderState("selected-account", "AAPL", 1m) with { FundAccountId = selected },
            CreateOrderState("other-account", "MSFT", 1m) with { FundAccountId = other }
        ]);
        manager.CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>())
            .Returns(KillSwitchSweepResult.From(2, 2, []));
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new StubAccountQueryService(call.Arg<Guid>()).GetAccountAsync(call.Arg<Guid>()));
        await using var app = await CreateAppAsync(services =>
        {
            RegisterSweepControls(services, manager);
            services.AddSingleton(accounts);
        }, FullBookPermissions);
        var client = app.GetTestClient();

        if (selector is null)
        {
            // Bodyless control: full-book authority over both accounts sweeps exactly once.
            (await client.PostAsync(SweepCommandPath, null)).StatusCode.Should().Be(HttpStatusCode.OK);
            await manager.Received(1).CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
            return;
        }

        var value = selector == "fundAccountId" ? selected.ToString("D") : "morning";
        var response = await client.PostAsync(SweepCommandPath, new StringContent(
            $"{{\"{selector}\":\"{value}\"}}", System.Text.Encoding.UTF8, "application/json"));

        // An operator intending one account must not cancel every account's working orders.
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        manager.GetOpenOrders().Should().HaveCount(2);
        await manager.DidNotReceive().CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelAll_MissingSweepDoesNotClaimAnEmptyOrVerifiedBook(bool throwAfterDispatch)
    {
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns(Array.Empty<OrderState>());
        manager.CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>())
            .Returns(throwAfterDispatch
                ? Task.FromException<KillSwitchSweepResult>(new IOException("private transport details"))
                : Task.FromResult<KillSwitchSweepResult>(null!));
        await using var app = await CreateAppAsync(services => services.AddSingleton(manager), FullBookPermissions);
        var result = await ReadActionResultAsync(await app.GetTestClient().PostAsync(SweepCommandPath, null));
        result.Status.Should().Be("Unknown");
        result.ActionId.Should().NotBeNullOrWhiteSpace();
        result.BrokerVerified.Should().BeFalse();
        result.BrokerViewUnavailable.Should().BeTrue();
        result.StillWorking.Should().BeNull();
        result.Message.Should().NotContain("private");
    }

    [Fact]
    public async Task CancelAll_RecoveryCarriesAllSurvivorsAndKeepsBrokerVerificationSeparate()
    {
        var survivors = Enumerable.Range(1, 12)
            .Select(i => new KillSwitchSweepFailure($"order-{i}", "AAPL", $"Order {i} requires reconciliation.")).ToArray();
        var manager = Substitute.For<IOrderManager>();
        manager.GetOpenOrders().Returns(Array.Empty<OrderState>());
        manager.CancelAllAsync(Arg.Any<OrderCancelAllCommand>(), Arg.Any<CancellationToken>())
            .Returns(KillSwitchSweepResult.From(13, 1, survivors) with
            {
                IncidentId = "incident-1",
                BrokerViewUnavailable = true,
                BrokerViewError = "private broker listing failure",
                EvidenceError = "private storage path"
            });
        await using var app = await CreateAppAsync(services => services.AddSingleton(manager), FullBookPermissions);
        var response = await app.GetTestClient().PostAsync(SweepCommandPath, null);
        var result = await ReadActionResultAsync(response);

        result.Status.Should().Be("Partial");
        result.StillWorking.Should().Equal(survivors);
        result.BrokerViewUnavailable.Should().BeTrue();
        result.BrokerVerified.Should().BeFalse();
        result.BrokerViewError.Should().NotBeNullOrWhiteSpace();
        result.IncidentId.Should().Be("incident-1");
        result.EvidenceRetained.Should().BeFalse();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private");
    }

    private static void RegisterSweepControls(IServiceCollection services, IOrderManager manager)
    {
        services.AddSingleton(manager);
        services.AddSingleton(new ExecutionOperatorControlService(
            new ExecutionOperatorControlOptions(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))),
            NullLogger<ExecutionOperatorControlService>.Instance));
    }
}
