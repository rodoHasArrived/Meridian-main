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
using Meridian.Identity;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterventionPreview_FundOwnedOrdersFollowExecutionReadScope(bool hasIntent)
    {
        var account = Guid.NewGuid();
        var fixture = new Fixture(RunType.Paper).WithStandardBook(account, hasIntent);
        const UserPermission permissions = UserPermission.ManageStrategies | UserPermission.ViewTrades;
        await using var app = await fixture.CreateAppAsync(permissions);

        var preview = await ReadAsync(app, "stop");

        preview.WorkingOrders.Count.Should().Be(3);
        preview.WorkingOrders.WithheldCount.Should().Be(1);
        preview.WorkingOrders.Orders.Select(order => order.OrderId).Should().Equal("o-1", "o-3");
        preview.Positions.RowsWithheld.Should().BeFalse();
        preview.Positions.Positions.Should().HaveCount(2);

        await using var granted = await fixture.CreateAppAsync(permissions, account);
        var authorized = await ReadAsync(granted, "stop");
        authorized.WorkingOrders.WithheldCount.Should().Be(0);
        authorized.WorkingOrders.Orders.Single(order => order.OrderId == "o-2").RemainingQuantity.Should().Be(60m);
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

    // Held orders in the fixtures below, written out by hand:
    //   h-1  this run, waiting for a decision        h-2  this run, approved and not yet sent
    //   h-3  this run, denied (can no longer send)   h-4  this strategy, an earlier run
    //   h-5  this strategy, recorded under the strategy identifier because the order named no run
    //   h-6  another strategy
    private static RiskEscalationEntry[] StandardHeldOrders() =>
    [
        Held("h-1", StrategyId, RunId, RiskEscalationStatus.PendingApproval, minute: 0),
        Held("h-2", StrategyId, RunId, RiskEscalationStatus.Approved, minute: 1),
        Held("h-3", StrategyId, RunId, RiskEscalationStatus.Denied, minute: 2),
        Held("h-4", StrategyId, "run-paper-0", RiskEscalationStatus.PendingApproval, minute: 3),
        Held("h-5", StrategyId, StrategyId, RiskEscalationStatus.PendingApproval, minute: 4),
        Held("h-6", "another-strategy", "run-other", RiskEscalationStatus.PendingApproval, minute: 5)
    ];

    [Fact]
    public async Task HeldOrders_OfTheCurrentRun_AreCountedAndListed_ApartFromTheOrderBook()
    {
        var fixture = new Fixture(RunType.Paper).WithStandardBook().WithHeldOrders(StandardHeldOrders());

        var preview = (await fixture.PreviewAsync(Tokens.ActionPause))!;

        var queue = preview.ApprovalQueue;
        queue.State.Should().Be(Tokens.Observed);
        queue.Count.Should().Be(2, "h-1 and h-2 carry this run's identifier and can still send an order");
        queue.AwaitingDecisionCount.Should().Be(1);
        queue.ApprovedNotSentCount.Should().Be(1);
        queue.BeingSentCount.Should().Be(0);
        queue.WithheldCount.Should().Be(0);
        queue.OtherRunCount.Should().Be(2, "h-4 names an earlier run and h-5 names no run at all");
        queue.Orders.Select(order => (order.ClientOrderId, order.Status)).Should().Equal(
            ("client-h-1", "PendingApproval"), ("client-h-2", "Approved"));
        queue.Orders[0].Should().BeEquivalentTo(new StrategyInterventionHeldOrderDto(
            "client-h-1", "AAPL", "Buy", "Limit", 100m, 187.50m, "PendingApproval", "Order notional above the review band",
            new DateTimeOffset(2026, 11, 2, 14, 30, 0, TimeSpan.Zero)));
        preview.WorkingOrders.Count.Should().Be(3, "held orders have not reached the order book and are not counted in it");
        preview.Effects.Should().Contain(effect =>
            effect.Code == "approval-queue-not-withdrawn" && effect.Applies == Tokens.EffectWillNot &&
            effect.Text == "Pausing does not withdraw the 2 order(s) of this run held for risk approval. " +
                           "They stay in the approval queue, and an approval given while the strategy is paused may still send them.");
        preview.Warnings.Should().Contain(
            "2 order(s) held for risk approval name this strategy but not its current run. This command is not tied to them.");
    }

    [Fact]
    public async Task HeldOrders_CountAnOrderOnce_AndSayWhenItIsAlreadyBeingSent()
    {
        // One order escalated twice (a second rule held it after the first was approved) is one
        // order with two entries. Another order's approved release is in progress.
        //   client-a: entry a-1 approved, entry a-2 waiting  -> one order, approved and not yet sent
        //   client-b: entry b-1 approved, release in flight  -> one order, being sent
        var first = Held("a-1", StrategyId, RunId, RiskEscalationStatus.Approved, minute: 0, clientOrderId: "client-a");
        var second = Held("a-2", StrategyId, RunId, RiskEscalationStatus.PendingApproval, minute: 1, clientOrderId: "client-a");
        var inFlight = Held("b-1", StrategyId, RunId, RiskEscalationStatus.Approved, minute: 2, clientOrderId: "client-b") with { ReleaseInFlight = true };
        var fixture = new Fixture(RunType.Paper).WithActiveSession().WithHeldOrders(first, second, inFlight);

        var preview = (await fixture.PreviewAsync(Tokens.ActionStop))!;

        preview.ApprovalQueue.Count.Should().Be(2, "three entries describe two orders");
        preview.ApprovalQueue.AwaitingDecisionCount.Should().Be(0);
        preview.ApprovalQueue.ApprovedNotSentCount.Should().Be(1);
        preview.ApprovalQueue.BeingSentCount.Should().Be(1);
        preview.ApprovalQueue.Orders.Select(order => (order.ClientOrderId, order.Status)).Should().Equal(
            ("client-a", "Approved"), ("client-b", "BeingSent"));
    }

    [Fact]
    public async Task Stop_WithASession_SaysWhichHeldOrdersTheEngineWithdraws_AndWhichItCannot()
    {
        var fixture = new Fixture(RunType.Paper).WithActiveSession().WithHeldOrders(StandardHeldOrders());

        var preview = (await fixture.PreviewAsync(Tokens.ActionStop))!;

        preview.Effects.Single(effect => effect.Code == "approval-queue-withdrawn").Text.Should().Be(
            "The engine attempts to withdraw the 2 order(s) of this run held for risk approval, so a later approval cannot send them. " +
            "It withdraws the ones this engine session itself recorded; one held before the host last restarted, or submitted outside the session, stays in the queue. " +
            "An order already being sent cannot be withdrawn. A withdrawal that fails is reported in the stop result.");
    }

    [Fact]
    public async Task HeldOrders_NoneForTheRun_IsAMeasuredZero_AndAnUnreadQueueIsUnknown()
    {
        var empty = (await new Fixture(RunType.Paper).WithHeldOrders(Held("h-6", "another-strategy", "run-other"))
            .PreviewAsync(Tokens.ActionStop))!;
        var absent = (await new Fixture(RunType.Paper).PreviewAsync(Tokens.ActionStop))!;
        var failing = new Fixture(RunType.Paper) { HeldOrders = () => throw new InvalidOperationException("queue offline") };
        var failed = (await failing.PreviewAsync(Tokens.ActionStop))!;

        empty.ApprovalQueue.State.Should().Be(Tokens.ObservedEmpty);
        empty.ApprovalQueue.Count.Should().Be(0);
        empty.ApprovalQueue.OtherRunCount.Should().Be(0);
        foreach (var unread in new[] { absent, failed })
        {
            unread.ApprovalQueue.State.Should().Be(Tokens.Unavailable);
            unread.ApprovalQueue.Count.Should().BeNull("an unread queue is unknown, not empty");
            unread.ApprovalQueue.Orders.Should().BeEmpty();
            unread.Effects.Single(effect => effect.Code == "approval-queue-not-withdrawn").Text.Should()
                .Contain("the approval queue could not be read; check it");
        }
    }

    [Fact]
    public async Task HeldOrders_WithNoOpenRun_AreNotAttributed_AndTheEffectDoesNotSayTheQueueWasUnread()
    {
        var fixture = new Fixture(RunType.Paper, ended: true).WithHeldOrders(StandardHeldOrders());

        var preview = (await fixture.PreviewAsync(Tokens.ActionStop))!;

        preview.ApprovalQueue.State.Should().Be(Tokens.Unavailable);
        preview.ApprovalQueue.Count.Should().BeNull();
        preview.ApprovalQueue.OtherRunCount.Should().Be(4, "h-1, h-2, h-4 and h-5 name the strategy and none can be tied to an open run");
        preview.Effects.Single(effect => effect.Code == "approval-queue-not-withdrawn").Text.Should()
            .Contain("none can be tied to an open run; check the approval queue")
            .And.NotContain("could not be read");
    }

    [Fact]
    public async Task HeldOrderRows_AreWithheldUnlessTheCallerMayReadThem_ButStillCounted()
    {
        var fixture = new Fixture(RunType.Paper).WithHeldOrders(StandardHeldOrders());
        var ordersOnly = new StrategyInterventionReadAccess(static _ => true, true);
        var oneRow = ordersOnly with { CanReadHeldOrder = static entry => entry.EscalationId == "h-2" };

        var none = (await fixture.PreviewAsync(Tokens.ActionPause, ordersOnly))!;
        var one = (await fixture.PreviewAsync(Tokens.ActionPause, oneRow))!;

        none.ApprovalQueue.Count.Should().Be(2);
        none.ApprovalQueue.WithheldCount.Should().Be(2, "access to order rows does not by itself grant held-order rows");
        none.ApprovalQueue.Orders.Should().BeEmpty();
        one.ApprovalQueue.WithheldCount.Should().Be(1);
        one.ApprovalQueue.Orders.Should().ContainSingle().Which.ClientOrderId.Should().Be("client-h-2");
    }

    [Fact]
    public async Task Endpoint_ReadsTheHostsApprovalQueue_AndListsRowsOnlyForACallerWhoMayManageOrders()
    {
        var root = Directory.CreateTempSubdirectory("meridian-intervention-held-");
        try
        {
            await using var queue = new RiskEscalationQueueService(
                NullLogger<RiskEscalationQueueService>.Instance,
                options: new RiskEscalationQueueOptions(Path.Combine(root.FullName, "escalations.json")));
            var mine = queue.Park(HeldRequest("client-1", StrategyId), "Order notional above the review band", runId: RunId);
            var approved = queue.Park(HeldRequest("client-2", StrategyId), "Order notional above the review band", runId: RunId);
            queue.Approve(approved.EscalationId, actor: "risk-desk", reason: "Reviewed synthetic order");
            var denied = queue.Park(HeldRequest("client-3", StrategyId), "Order notional above the review band", runId: RunId);
            queue.Deny(denied.EscalationId, actor: "risk-desk", reason: "Declined synthetic order");
            queue.Park(HeldRequest("client-4", "another-strategy"), "Order notional above the review band", runId: "run-other");
            var fixture = new Fixture(RunType.Paper) { ApprovalQueue = queue };

            // The approval queue's own listing needs ManageOrders. Trade-view access is not enough.
            await using var orderDesk = await fixture.CreateAppAsync(UserPermission.ManageStrategies | UserPermission.ManageOrders);
            await using var tradeViewer = await fixture.CreateAppAsync(UserPermission.ManageStrategies | UserPermission.ViewTrades);
            await using var controller = await fixture.CreateAppAsync(UserPermission.ManageStrategies);
            var full = await ReadAsync(orderDesk, Tokens.ActionStop);

            full.ApprovalQueue.State.Should().Be(Tokens.Observed);
            full.ApprovalQueue.Count.Should().Be(2, "the denied order can no longer be sent and the fourth belongs to another strategy");
            full.ApprovalQueue.AwaitingDecisionCount.Should().Be(1);
            full.ApprovalQueue.ApprovedNotSentCount.Should().Be(1);
            full.ApprovalQueue.Orders.Select(order => order.ClientOrderId).Should().Equal("client-1", "client-2");
            foreach (var app in new[] { tradeViewer, controller })
            {
                var response = await app.GetTestClient().GetAsync($"/api/strategies/{StrategyId}/intervention-preview?action=stop");
                var body = await response.Content.ReadAsStringAsync();
                var countsOnly = JsonSerializer.Deserialize<StrategyInterventionPreviewDto>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                countsOnly.ApprovalQueue.Count.Should().Be(2);
                countsOnly.ApprovalQueue.WithheldCount.Should().Be(2);
                countsOnly.ApprovalQueue.Orders.Should().BeEmpty();
                body.Should().NotContain("client-1").And.NotContain("review band");
            }

            (await orderDesk.GetTestClient().GetStringAsync($"/api/strategies/{StrategyId}/intervention-preview?action=stop"))
                .Should().NotContain(mine.EscalationId, "the approval identifier releases the order and is not part of a preview");
            queue.GetUnresolved().Should().HaveCount(3, "reading the preview withdraws nothing");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Endpoint_WithoutAnApprovalQueue_ReportsItUnknown()
    {
        await using var app = await new Fixture(RunType.Paper).CreateAppAsync(UserPermission.ManageStrategies);

        var preview = await ReadAsync(app, Tokens.ActionPause);

        preview.ApprovalQueue.State.Should().Be(Tokens.Unavailable);
        preview.ApprovalQueue.Count.Should().BeNull();
    }

    private static ExecutionSdk.OrderRequest HeldRequest(string clientOrderId, string strategyId) => new()
    {
        Symbol = "AAPL",
        Side = ExecutionSdk.OrderSide.Buy,
        Type = ExecutionSdk.OrderType.Limit,
        Quantity = 100m,
        LimitPrice = 187.50m,
        ClientOrderId = clientOrderId,
        StrategyId = strategyId
    };

    private static RiskEscalationEntry Held(
        string escalationId,
        string strategyId,
        string? runId,
        RiskEscalationStatus status = RiskEscalationStatus.PendingApproval,
        int minute = 0,
        string? clientOrderId = null) =>
        new(escalationId, HeldRequest(clientOrderId ?? $"client-{escalationId}", strategyId), "Order notional above the review band",
            RuleName: "Notional band", Actor: "strategy", RunId: runId, CorrelationId: runId,
            ParkedAt: new DateTimeOffset(2026, 11, 2, 14, 30, 0, TimeSpan.Zero).AddMinutes(minute), Status: status);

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

        public Fixture WithStandardBook(Guid? partialFillAccount = null, bool hasIntent = false)
        {
            var orders = new[]
            {
                Order("o-1", StrategyId, RunId, minute: 0),
                Order("o-2", StrategyId, RunId, filled: 40m, status: ExecutionSdk.OrderStatus.PartiallyFilled, minute: 1)
                    with { FundAccountId = partialFillAccount, IntentId = hasIntent ? Guid.NewGuid() : null },
                Order("o-3", StrategyId, RunId, status: ExecutionSdk.OrderStatus.PendingNew, minute: 2),
                Order("o-4", StrategyId, "run-paper-0", minute: 3),
                Order("o-5", "another-strategy", "run-other", minute: 4)
            };
            return WithOrders(orders).WithPositions(
                new ExecutionPosition("AAPL", 60, 185m, 150m, 0m),
                new ExecutionPosition("MSFT", -25, 410m, -40m, 0m),
                new ExecutionPosition("ZZZ", 0, 0m, 0m, 12m));
        }

        /// <summary>The approval queue's entries; null when the host has no approval queue.</summary>
        public Func<IReadOnlyList<RiskEscalationEntry>>? HeldOrders { get; set; }

        /// <summary>A real approval queue for the HTTP host; null leaves the host without one.</summary>
        public RiskEscalationQueueService? ApprovalQueue { get; set; }

        public Fixture WithHeldOrders(params RiskEscalationEntry[] entries)
        {
            HeldOrders = () => entries;
            return this;
        }

        public StrategyInterventionPreviewService Service() =>
            new(_manager, Orders, Portfolios, liveAuthorization: null, TimeProvider.System,
                PaperSessionBook is null ? null : _ => PaperSessionBook, HeldOrders);

        public Task<StrategyInterventionPreviewDto?> PreviewAsync(string action, StrategyInterventionReadAccess? access = null) =>
            Service().PreviewAsync(StrategyId, action, access ?? StrategyInterventionReadAccess.Full);

        public async Task<WebApplication> CreateAppAsync(UserPermission permissions, Guid? grantedAccount = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseTestServer();
            builder.Services.AddRateLimiter(options => options.AddPolicy(
                UiEndpoints.MutationRateLimitPolicy,
                _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("intervention-preview-test")));
            if (grantedAccount is { } account)
            {
                var scopes = Substitute.For<IScopedAuthorizationService>();
                scopes.AuthorizeManyAsync("operator", UserPermission.ViewTrades, AccessScopeKindDto.Account,
                        Arg.Any<IReadOnlyCollection<Guid>>(), permissions, Arg.Any<CancellationToken>())
                    .Returns(new Dictionary<Guid, ScopedAuthorizationDecisionDto>
                    {
                        [account] = new(true, "operator", UserPermission.ViewTrades, AccessScopeKindDto.Account, account, "Granted")
                    });
                builder.Services.AddSingleton(scopes);
            }
            builder.Services.AddSingleton(_manager);
            builder.Services.AddSingleton(Orders);
            builder.Services.AddSingleton(Portfolios!);
            if (ApprovalQueue is not null)
                builder.Services.AddSingleton(ApprovalQueue);

            var app = builder.Build();
            app.UseRateLimiter();
            app.Use(async (context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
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
