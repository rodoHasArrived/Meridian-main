using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Models;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;
using Tokens = Meridian.Contracts.Workstation.StrategyInterventionTokens;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A preview states what pausing or stopping would act on. Every expected count below is written
/// from the fixture's order book by hand, not read back from the service.
/// </summary>
public sealed class StrategyInterventionPreviewTests
{
    private const string StrategyId = "mean-reversion";
    private const string RunId = "run-paper-1";

    [Fact]
    public async Task Stop_OnPaperRunWithWorkingOrders_CountsThemAndSaysCompletionIsBlocked()
    {
        // Run-paper-1 owns three open orders, one of them 40 of 100 filled. Two more orders belong
        // to someone else. The run owns
        // its paper session, which holds 30 shares of AAPL.
        var fixture = new Fixture(RunType.Paper) { PaperSessionBook = [new ExecutionPosition("AAPL", 30, 185m, 0m, 0m)] }
            .WithStandardBook();

        var preview = await fixture.PreviewAsync(Tokens.ActionStop);

        preview!.CommandAccepted.Should().BeTrue();
        preview.RunId.Should().Be(RunId);
        preview.RunMode.Should().Be("Paper");
        preview.WorkingOrders.State.Should().Be(Tokens.Observed);
        preview.WorkingOrders.Count.Should().Be(3);
        preview.WorkingOrders.PartiallyFilledCount.Should().Be(1);
        preview.WorkingOrders.WithheldCount.Should().Be(0);
        preview.WorkingOrders.OtherRunCount.Should().Be(1, "one open order names the strategy under an earlier run");
        preview.WorkingOrders.Orders.Select(order => order.OrderId).Should().Equal("o-1", "o-2", "o-3");
        preview.WorkingOrders.Orders[1].RemainingQuantity.Should().Be(60m, "100 ordered less 40 filled");

        var blocks = preview.Effects.Should().ContainSingle(effect => effect.Applies == Tokens.EffectBlocks).Subject;
        blocks.Code.Should().Be("paper-completion-needs-no-working-orders");
        blocks.Text.Should().Contain("With 3 still open");
        preview.Effects.Should().Contain(effect =>
            effect.Code == "orders-not-cancelled" && effect.Applies == Tokens.EffectWillNot && effect.Text.Contains("the 3 open order(s)"));
        preview.Effects.Should().Contain(effect =>
            effect.Code == "approval-queue-not-withdrawn" && effect.Applies == Tokens.EffectWillNot,
            "no engine session is bound in this fixture, so nothing withdraws the approval queue");
        preview.Effects.Should().NotContain(effect => effect.Code == "approval-queue-withdrawn");
        preview.Warnings.Should().ContainSingle().Which.Should().Contain("1 open order(s) name this strategy but not its current run");
        preview.Positions.Positions.Should().Equal([new StrategyInterventionPositionDto("AAPL", 30)],
            "a run that owns a paper session is read from that session, not from the engine registry");
    }

    [Fact]
    public async Task Stop_OnPaperRunWithoutItsOwnSession_ListsWorkingOrdersButClaimsNoBlock()
    {
        // The completion rule belongs to a run-owned paper session. Without one the engine does
        // not refuse completion, so the preview must not say it will.
        var fixture = new Fixture(RunType.Paper).WithStandardBook();

        var preview = await fixture.PreviewAsync(Tokens.ActionStop);

        preview!.WorkingOrders.Count.Should().Be(3);
        preview.Effects.Should().NotContain(effect => effect.Applies == Tokens.EffectBlocks);
        preview.Effects.Should().Contain(effect =>
            effect.Code == "orders-not-cancelled" && effect.Text.Contains("the 3 open order(s)"));
    }

    [Fact]
    public async Task EngineSession_DecidesWhatIsPromised_AndAcceptsAStopTheTransitionRuleWouldRefuse()
    {
        // The engine binds its session before the strategy leaves Registered. The manager accepts
        // a stop for a bound session without consulting the transition rule, so the preview must.
        var fixture = new Fixture(RunType.Paper, status: StrategyStatus.Registered).WithStandardBook().WithActiveSession();

        var stop = await fixture.PreviewAsync(Tokens.ActionStop);
        stop!.Status.Should().Be("Registered");
        stop.CommandAccepted.Should().BeTrue();
        stop.Effects.Should().Contain(effect =>
            effect.Code == "approval-queue-withdrawn" && effect.Applies == Tokens.EffectWill && effect.Text.Contains("attempts to withdraw"));

        var pause = await fixture.PreviewAsync(Tokens.ActionPause);
        pause!.CommandAccepted.Should().BeFalse("a pause still rests on the transition rule");
        pause.Effects.Should().Contain(effect => effect.Code == "strategy-stops-deciding");
        pause.Effects.Should().Contain(effect => effect.Code == "fills-still-processed");
        pause.Effects.Should().Contain(effect =>
            effect.Code == "approval-queue-not-withdrawn" && effect.Applies == Tokens.EffectWillNot);
    }

    [Fact]
    public async Task WithoutAnEngineSession_ThePreviewVouchesForLess()
    {
        var fixture = new Fixture(RunType.Paper).WithStandardBook();

        var pause = await fixture.PreviewAsync(Tokens.ActionPause);

        pause!.Effects.Should().Contain(effect => effect.Code == "strategy-asked-to-pause");
        pause.Effects.Should().NotContain(effect => effect.Code == "strategy-stops-deciding" || effect.Code == "fills-still-processed");
    }

    [Fact]
    public async Task FractionalHolding_IsAnOpenPosition_NotAMeasuredZero()
    {
        // Half a share rounds to zero whole shares; the exact quantity is what is held.
        var fractional = Substitute.For<ExecutionSdk.IPosition>();
        fractional.Symbol.Returns("BRK");
        fractional.Quantity.Returns(0L);
        fractional.ExactQuantity.Returns(0.5m);
        var fixture = new Fixture(RunType.Paper) { PaperSessionBook = [fractional] };

        var preview = await fixture.PreviewAsync(Tokens.ActionStop);

        preview!.Positions.State.Should().Be(Tokens.Observed);
        preview.Positions.Positions.Should().Equal(new StrategyInterventionPositionDto("BRK", 0.5m));
        preview.Positions.Detail.Should().StartWith("The run's paper session holds 1 open position(s)");
    }

    [Fact]
    public async Task Pause_LeavesOrdersAndPositionsInPlace_AndNeverReportsLiquidation()
    {
        var fixture = new Fixture(RunType.Paper).WithStandardBook();

        var preview = await fixture.PreviewAsync(Tokens.ActionPause);

        preview!.CommandAccepted.Should().BeTrue();
        preview.Effects.Should().NotContain(effect => effect.Applies == Tokens.EffectBlocks);
        preview.Effects.Should().Contain(effect =>
            effect.Code == "orders-not-cancelled" && effect.Text.Contains("can still fill while the strategy is paused"));

        // AAPL long 60 and MSFT short 25 are open; the flat ZZZ row is not a position.
        preview.Positions.State.Should().Be(Tokens.Observed);
        preview.Positions.Count.Should().Be(2);
        preview.Positions.Positions.Should().Equal(
            new StrategyInterventionPositionDto("AAPL", 60),
            new StrategyInterventionPositionDto("MSFT", -25));
        preview.Positions.Detail.Should().Contain("can be shared with other activity on the account",
            "outside a run-owned paper session the registered book is the account book");
        preview.Effects.Should().Contain(effect =>
            effect.Code == "positions-not-closed" && effect.Applies == Tokens.EffectWillNot &&
            effect.Text.Contains("the 2 open position(s)") && effect.Text.Contains("No liquidation order is created"));
        preview.Authorization.State.Should().Be(Tokens.NotApplicable);
        preview.Effects.Should().NotContain(effect => effect.Code == "authorization-not-withdrawn");
    }

    [Fact]
    public async Task Preview_SendsNoCommandAndCancelsNothing()
    {
        var fixture = new Fixture(RunType.Paper).WithStandardBook();

        await fixture.PreviewAsync(Tokens.ActionPause);
        await fixture.PreviewAsync(Tokens.ActionStop);

        fixture.Strategy.PauseCalls.Should().Be(0);
        fixture.Strategy.StopCalls.Should().Be(0);
        fixture.Strategy.Status.Should().Be(StrategyStatus.Running);
        await fixture.Orders.DidNotReceiveWithAnyArgs().CancelOrderAsync(default!, default);
        await fixture.Orders.DidNotReceiveWithAnyArgs().PlaceOrderAsync(default!, default);
    }

    [Fact]
    public async Task EmptyBook_IsAMeasuredZero_AndStopIsNotBlocked()
    {
        var fixture = new Fixture(RunType.Paper).WithOrders().WithPositions();

        var preview = await fixture.PreviewAsync(Tokens.ActionStop);

        preview!.WorkingOrders.State.Should().Be(Tokens.ObservedEmpty);
        preview.WorkingOrders.Count.Should().Be(0);
        preview.Positions.State.Should().Be(Tokens.ObservedEmpty);
        preview.Positions.Count.Should().Be(0);
        preview.Effects.Should().NotContain(effect => effect.Applies == Tokens.EffectBlocks);
        preview.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingSources_AreUnknown_NotZero()
    {
        var fixture = new Fixture(RunType.Paper) { Orders = null!, Portfolios = null };

        var preview = await fixture.PreviewAsync(Tokens.ActionStop);

        preview!.WorkingOrders.State.Should().Be(Tokens.Unavailable);
        preview.WorkingOrders.Count.Should().BeNull();
        preview.WorkingOrders.OtherRunCount.Should().BeNull();
        preview.Positions.State.Should().Be(Tokens.Unavailable);
        preview.Positions.Count.Should().BeNull();
        preview.Positions.Detail.Should().Contain("unknown, not flat");
        preview.Effects.Should().Contain(effect =>
            effect.Code == "orders-not-cancelled" && effect.Text.Contains("the open orders could not be read"));
        preview.Effects.Should().NotContain(effect => effect.Applies == Tokens.EffectBlocks,
            "an unread order book supports no claim that completion is blocked");
    }

    [Fact]
    public async Task RestrictedReader_GetsCountsButNoRows()
    {
        var fixture = new Fixture(RunType.Paper).WithStandardBook();

        var preview = await fixture.PreviewAsync(
            Tokens.ActionStop,
            new StrategyInterventionReadAccess(order => order.OrderId == "o-1", CanReadPositions: false));

        preview!.WorkingOrders.Count.Should().Be(3);
        preview.WorkingOrders.WithheldCount.Should().Be(2);
        preview.WorkingOrders.Orders.Should().ContainSingle().Which.OrderId.Should().Be("o-1");
        preview.Positions.Count.Should().Be(2);
        preview.Positions.RowsWithheld.Should().BeTrue();
        preview.Positions.Positions.Should().BeEmpty();
    }

    [Fact]
    public async Task EndedRun_HasNothingToPause_AndAttributesNoOrders()
    {
        var fixture = new Fixture(RunType.Paper, ended: true).WithStandardBook();

        var preview = await fixture.PreviewAsync(Tokens.ActionPause);

        preview!.RunId.Should().BeNull();
        preview.CommandAccepted.Should().BeFalse();
        preview.CommandRefusal.Should().Be("The strategy has no open run to pause.");
        preview.WorkingOrders.State.Should().Be(Tokens.Unavailable);
        preview.WorkingOrders.Count.Should().BeNull();
        preview.WorkingOrders.OtherRunCount.Should().Be(4, "all four orders naming the strategy are now unattributed");
        preview.Positions.State.Should().Be(Tokens.Unavailable);
    }

    [Fact]
    public async Task RunEndedInTheRepository_IsNotTreatedAsOpen_EvenWhileTheRegistrationStillHoldsIt()
    {
        // An engine session records the end of a run in the repository; the registration keeps
        // the entry it was given. The preview must read what a command would read.
        var fixture = new Fixture(RunType.Paper).WithStandardBook();
        var registered = fixture.RegisteredRun;
        fixture.Repository.GetRunByIdAsync(RunId, Arg.Any<CancellationToken>())
            .Returns(registered with { EndedAt = registered.StartedAt.AddHours(2) });

        var preview = await fixture.PreviewAsync(Tokens.ActionStop);

        preview!.RunId.Should().BeNull();
        preview.WorkingOrders.State.Should().Be(Tokens.Unavailable);
        preview.Positions.State.Should().Be(Tokens.Unavailable);
    }

    [Fact]
    public async Task PauseOfAStoppedStrategy_IsRefusedWithTheLifecycleReason()
    {
        var fixture = new Fixture(RunType.Paper, status: StrategyStatus.Stopped).WithStandardBook();

        var preview = await fixture.PreviewAsync(Tokens.ActionPause);

        preview!.Status.Should().Be("Stopped");
        preview.CommandAccepted.Should().BeFalse();
        preview.CommandRefusal.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task LiveRun_WithoutAuthorizationService_ReportsAuthorizationUnknownAndNotWithdrawn()
    {
        var fixture = new Fixture(RunType.Live).WithStandardBook();

        var preview = await fixture.PreviewAsync(Tokens.ActionStop);

        preview!.Authorization.State.Should().Be(Tokens.Unavailable);
        preview.Effects.Should().Contain(effect =>
            effect.Code == "authorization-not-withdrawn" && effect.Applies == Tokens.EffectWillNot);
        preview.Effects.Should().NotContain(effect => effect.Applies == Tokens.EffectBlocks,
            "the working-order completion rule belongs to paper runs");
    }

    [Fact]
    public async Task LargeBook_ListsFiftyRowsAndCountsAll()
    {
        var fixture = new Fixture(RunType.Paper).WithPositions();
        fixture.WithOrders(Enumerable.Range(0, 60)
            .Select(index => Order($"o-{index:000}", StrategyId, RunId, minute: index))
            .ToArray());

        var preview = await fixture.PreviewAsync(Tokens.ActionPause);

        preview!.WorkingOrders.Count.Should().Be(60);
        preview.WorkingOrders.Orders.Should().HaveCount(StrategyInterventionPreviewService.MaxOrderRows);
        preview.WorkingOrders.Orders[0].OrderId.Should().Be("o-000");
        preview.WorkingOrders.Detail.Should().Contain("the first 50 are listed");
    }

    [Fact]
    public async Task UnregisteredStrategy_HasNoPreview_AndUnknownActionIsRejected()
    {
        var fixture = new Fixture(RunType.Paper);

        (await fixture.Service().PreviewAsync("unknown", Tokens.ActionStop, StrategyInterventionReadAccess.Full))
            .Should().BeNull();
        var act = () => fixture.Service().PreviewAsync(StrategyId, "liquidate", StrategyInterventionReadAccess.Full);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(UserPermission.ViewStrategies, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ViewStrategies | UserPermission.ViewTrades, HttpStatusCode.Forbidden)]
    public async Task Endpoint_RequiresThePermissionThatSendsTheCommand(UserPermission permissions, HttpStatusCode expected)
    {
        var fixture = new Fixture(RunType.Paper).WithStandardBook();
        await using var app = await fixture.CreateAppAsync(permissions);

        var response = await app.GetTestClient().GetAsync($"/api/strategies/{StrategyId}/intervention-preview?action=stop");

        response.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task Endpoint_RejectsUnknownActionAndUnknownStrategy()
    {
        var fixture = new Fixture(RunType.Paper).WithStandardBook();
        await using var app = await fixture.CreateAppAsync(UserPermission.ManageStrategies);
        var client = app.GetTestClient();

        (await client.GetAsync($"/api/strategies/{StrategyId}/intervention-preview")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync($"/api/strategies/{StrategyId}/intervention-preview?action=liquidate")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync("/api/strategies/unknown/intervention-preview?action=stop")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Endpoint_WithoutTradeReadAccess_ReturnsCountsAndWithholdsRows()
    {
        var fixture = new Fixture(RunType.Paper).WithStandardBook();
        await using var app = await fixture.CreateAppAsync(UserPermission.ManageStrategies);

        var preview = await ReadAsync(app, "stop");

        preview.WorkingOrders.Count.Should().Be(3);
        preview.WorkingOrders.WithheldCount.Should().Be(3);
        preview.WorkingOrders.Orders.Should().BeEmpty();
        preview.Positions.Count.Should().Be(2);
        preview.Positions.RowsWithheld.Should().BeTrue();
        preview.Effects.Should().Contain(effect =>
            effect.Code == "orders-not-cancelled" && effect.Text.Contains("the 3 open order(s)"),
            "the operator still learns three orders stay open without seeing their rows");
    }

    [Fact]
    public async Task Endpoint_WithTradeReadAccess_ListsUnscopedOrdersAndWithholdsAccountBoundOnes()
    {
        // o-2 carries an order intent and a fund account. No scoped-authorization service is
        // registered in this host, so the account cannot be confirmed and its row is withheld,
        // which is the rule GET /api/execution/orders applies.
        var fixture = new Fixture(RunType.Paper).WithStandardBook(accountBoundOrderId: "o-2");
        await using var app = await fixture.CreateAppAsync(UserPermission.ManageStrategies | UserPermission.ViewTrades);

        var preview = await ReadAsync(app, "stop");

        preview.WorkingOrders.Count.Should().Be(3);
        preview.WorkingOrders.WithheldCount.Should().Be(1);
        preview.WorkingOrders.Orders.Select(order => order.OrderId).Should().Equal("o-1", "o-3");
        preview.Positions.RowsWithheld.Should().BeFalse();
        preview.Positions.Positions.Should().HaveCount(2);
        fixture.Strategy.StopCalls.Should().Be(0);
    }

    [Fact]
    public async Task Endpoint_ForAnAccountBoundRun_WithholdsEveryRowFromACallerWithoutThatAccount()
    {
        // The run is bound to a fund account. The caller has global trade-read permission, but
        // this host has no scoped-authorization service, so access to the account is unconfirmed.
        var fixture = new Fixture(RunType.Paper, fundAccountId: Guid.NewGuid()).WithStandardBook();
        await using var app = await fixture.CreateAppAsync(UserPermission.ManageStrategies | UserPermission.ViewTrades);

        var preview = await ReadAsync(app, "stop");

        preview.WorkingOrders.Count.Should().Be(3);
        preview.WorkingOrders.WithheldCount.Should().Be(3);
        preview.WorkingOrders.Orders.Should().BeEmpty();
        preview.Positions.Count.Should().Be(2);
        preview.Positions.RowsWithheld.Should().BeTrue();
        preview.Positions.Positions.Should().BeEmpty("symbols and quantities belong to an account the caller cannot read");
    }

    private static async Task<StrategyInterventionPreviewDto> ReadAsync(WebApplication app, string action)
    {
        var response = await app.GetTestClient().GetAsync($"/api/strategies/{StrategyId}/intervention-preview?action={action}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<StrategyInterventionPreviewDto>())!;
    }

    private static ExecutionSdk.OrderState Order(
        string orderId,
        string? strategyId,
        string? runId,
        decimal quantity = 100m,
        decimal filled = 0m,
        ExecutionSdk.OrderStatus status = ExecutionSdk.OrderStatus.Accepted,
        int minute = 0) =>
        new()
        {
            OrderId = orderId,
            Symbol = "AAPL",
            Side = ExecutionSdk.OrderSide.Buy,
            Type = ExecutionSdk.OrderType.Limit,
            Quantity = quantity,
            FilledQuantity = filled,
            LimitPrice = 187.50m,
            Status = status,
            CreatedAt = new DateTimeOffset(2026, 11, 2, 14, 30, 0, TimeSpan.Zero).AddMinutes(minute),
            StrategyId = strategyId,
            RunId = runId
        };

    private sealed class Fixture
    {
        private readonly StrategyLifecycleManager _manager;

        public Fixture(
            RunType runType,
            bool ended = false,
            StrategyStatus status = StrategyStatus.Running,
            Guid? fundAccountId = null)
        {
            Strategy = new StubStrategy(StrategyId, status);
            var run = StrategyRunEntry.StartWithEvidence(StrategyId, "Mean reversion", runType, RunId);
            if (ended)
            {
                run = run with { EndedAt = run.StartedAt.AddHours(1) };
            }

            if (fundAccountId is { } account)
            {
                run = run with { FundAccountId = account };
            }

            RegisteredRun = run;
            _manager = new StrategyLifecycleManager(Repository, NullLogger<StrategyLifecycleManager>.Instance);
            _manager.Register(Strategy, run);
            WithOrders();
        }

        public StubStrategy Strategy { get; }
        public IStrategyRepository Repository { get; } = Substitute.For<IStrategyRepository>();
        public StrategyRunEntry RegisteredRun { get; }
        public ExecutionSdk.IOrderManager Orders { get; set; } = Substitute.For<ExecutionSdk.IOrderManager>();
        public PortfolioRegistry? Portfolios { get; set; } = new();

        /// <summary>Positions of the paper session the run opened for itself; null when it has none.</summary>
        public IReadOnlyCollection<ExecutionSdk.IPosition>? PaperSessionBook { get; set; }

        /// <summary>Binds an engine session to the registered run, as the engine does on launch.</summary>
        public Fixture WithActiveSession()
        {
            _manager.RegisterSession(Strategy, RegisteredRun,
                _ => throw new InvalidOperationException("A preview must not stop the session."));
            return this;
        }

        public Fixture WithOrders(params ExecutionSdk.OrderState[] orders)
        {
            Orders.GetOpenOrders().Returns(orders);
            return this;
        }

        public Fixture WithPositions(params ExecutionPosition[] positions)
        {
            var portfolio = Substitute.For<IMultiAccountPortfolioState>();
            portfolio.Positions.Returns(positions.ToDictionary(
                static position => position.Symbol,
                static position => (ExecutionSdk.IPosition)position));
            Portfolios!.Register(RunId, portfolio);
            return this;
        }

        public Fixture WithStandardBook(string? accountBoundOrderId = null)
        {
            var orders = new[]
            {
                Order("o-1", StrategyId, RunId, minute: 0),
                Order("o-2", StrategyId, RunId, filled: 40m, status: ExecutionSdk.OrderStatus.PartiallyFilled, minute: 1),
                Order("o-3", StrategyId, RunId, status: ExecutionSdk.OrderStatus.PendingNew, minute: 2),
                Order("o-4", StrategyId, "run-paper-0", minute: 3),
                Order("o-5", "another-strategy", "run-other", minute: 4)
            };
            if (accountBoundOrderId is not null)
            {
                orders = orders
                    .Select(order => order.OrderId == accountBoundOrderId
                        ? order with { IntentId = Guid.NewGuid(), FundAccountId = Guid.NewGuid() }
                        : order)
                    .ToArray();
            }

            return WithOrders(orders).WithPositions(
                new ExecutionPosition("AAPL", 60, 185m, 150m, 0m),
                new ExecutionPosition("MSFT", -25, 410m, -40m, 0m),
                new ExecutionPosition("ZZZ", 0, 0m, 0m, 12m));
        }

        public StrategyInterventionPreviewService Service() =>
            new(_manager, Orders, Portfolios, liveAuthorization: null, TimeProvider.System,
                PaperSessionBook is null ? null : _ => PaperSessionBook);

        public Task<StrategyInterventionPreviewDto?> PreviewAsync(string action, StrategyInterventionReadAccess? access = null) =>
            Service().PreviewAsync(StrategyId, action, access ?? StrategyInterventionReadAccess.Full);

        public async Task<WebApplication> CreateAppAsync(UserPermission permissions)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseTestServer();
            builder.Services.AddRateLimiter(options => options.AddPolicy(
                UiEndpoints.MutationRateLimitPolicy,
                _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("intervention-preview-test")));
            builder.Services.AddSingleton(_manager);
            builder.Services.AddSingleton(Orders);
            builder.Services.AddSingleton(Portfolios!);

            var app = builder.Build();
            app.UseRateLimiter();
            app.Use(async (context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
                await next();
            });
            app.MapStrategyLifecycleEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await app.StartAsync();
            return app;
        }
    }

    private sealed class StubStrategy(string strategyId, StrategyStatus status) : ILiveStrategy
    {
        public string Name => strategyId;
        public string StrategyId => strategyId;
        public StrategyStatus Status { get; private set; } = status;
        public int PauseCalls { get; private set; }
        public int StopCalls { get; private set; }

        public Task StartAsync(IExecutionContext ctx, CancellationToken ct = default)
        {
            Status = StrategyStatus.Running;
            return Task.CompletedTask;
        }

        public Task PauseAsync(CancellationToken ct = default)
        {
            PauseCalls++;
            Status = StrategyStatus.Paused;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            StopCalls++;
            Status = StrategyStatus.Stopped;
            return Task.CompletedTask;
        }

        public void Initialize(IBacktestContext ctx) { }
        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }
}
