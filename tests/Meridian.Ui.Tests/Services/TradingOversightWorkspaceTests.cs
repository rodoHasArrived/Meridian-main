using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Trading;
using NSubstitute;

namespace Meridian.Ui.Tests.Services;

public sealed class TradingOversightWorkspaceTests
{
    private static readonly DateTimeOffset Observed = new(2026, 12, 16, 14, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("OperatorTicket", "Ticket")]
    [InlineData("PositionAction", "Position")]
    [InlineData("EscalationRelease", "Release")]
    [InlineData("StrategyRun", "Strategy")]
    [InlineData("Unattributed", "Untyped")]
    [InlineData(null, "Not available")]
    public void OriginLabel_MatchesTheBrowserOriginColumn(string? origin, string expected)
        => TradingOversightWorkspace.OriginLabel(origin).Should().Be(expected);

    [Fact]
    public async Task LoadOrders_ShowsEachOrdersOrigin()
    {
        var client = Substitute.For<IWorkstationTradingOversightApiClient>();
        client.GetWorkingOrdersAsync(Arg.Any<CancellationToken>()).Returns(ApiResponse<TradingOrdersView>.Ok(new TradingOrdersView(
            [
                new WorkstationTradingOrderRow("o-1", "AAPL", "Buy", "Limit", "100", "190.25", "Accepted", "14:01:00 UTC", "StrategyRun"),
                new WorkstationTradingOrderRow("o-2", "MSFT", "Sell", "Market", "5", "—", "Accepted", "14:02:00 UTC", null)
            ],
            new WorkstationManualOrderEntry(false, "ManualIntentContractMissing", "Live manual orders need a reviewed manual-intent authority."),
            OrdersAvailable: true)));
        var workspace = new TradingOversightWorkspace(client);

        await workspace.LoadOrdersAsync();

        workspace.Orders.Select(order => order.Origin).Should().Equal("Strategy", "Not available");
        workspace.Orders[1].OriginDescription.Should().Be("The server did not report how this order was created.");
        workspace.OrdersStatus.Should().Be("2 working order(s); 1 from strategies.");
        workspace.ManualOrderEntryText.Should().Be("Manual orders are not available: Live manual orders need a reviewed manual-intent authority..");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task LoadOrders_WithoutAConfirmedPopulation_IsUnknownNotEmpty(bool? available)
    {
        var client = Substitute.For<IWorkstationTradingOversightApiClient>();
        client.GetWorkingOrdersAsync(Arg.Any<CancellationToken>())
            .Returns(ApiResponse<TradingOrdersView>.Ok(new TradingOrdersView([], OrdersAvailable: available)));
        var workspace = new TradingOversightWorkspace(client);

        await workspace.LoadOrdersAsync();

        workspace.Orders.Should().BeEmpty();
        workspace.OrdersStatus.Should().Contain("unknown — not zero");
    }

    [Fact]
    public async Task Preview_ShowsTheServersEffectsAndRefusal_AndNeverClaimsToSendTheCommand()
    {
        var client = Substitute.For<IWorkstationTradingOversightApiClient>();
        client.GetInterventionPreviewAsync("momentum", "stop", Arg.Any<CancellationToken>())
            .Returns(ApiResponse<StrategyInterventionPreviewDto>.Ok(new StrategyInterventionPreviewDto(
                StrategyId: "momentum",
                Action: "stop",
                ObservedAt: Observed,
                Status: "Running",
                RunId: "run-7",
                RunMode: "Paper",
                CommandAccepted: true,
                CommandRefusal: null,
                WorkingOrders: new StrategyInterventionWorkingOrdersDto(StrategyInterventionTokens.Observed, 1, 1, 0, 0,
                    [new StrategyInterventionOrderDto("o-1", "AAPL", "Buy", "Limit", 100m, 40m, 60m, 190.25m, null, "PartiallyFilled", Observed)],
                    "Read from the order manager."),
                Positions: new StrategyInterventionPositionsDto(StrategyInterventionTokens.Unavailable, null, false, [], "The run book could not be read."),
                Authorization: new StrategyInterventionAuthorizationDto(StrategyInterventionTokens.NotApplicable, "Paper runs have no live authorization."),
                Effects:
                [
                    new StrategyInterventionEffectDto("cancel-orders", StrategyInterventionTokens.EffectWillNot, "Stop does not cancel working orders."),
                    new StrategyInterventionEffectDto("halt", StrategyInterventionTokens.EffectWill, "The strategy stops generating orders.")
                ],
                Warnings: ["Positions are unknown."])
            {
                ApprovalQueue = new StrategyInterventionApprovalQueueDto(StrategyInterventionTokens.ObservedEmpty, 0, 0, 0, 0, 0, 0, [], "No held orders.")
            }));
        var workspace = new TradingOversightWorkspace(client);

        await workspace.PreviewAsync("momentum", StrategyInterventionTokens.ActionStop);

        workspace.PreviewHeadline.Should().Be("Stop preview for momentum (Running, run run-7 Paper), observed 2026-12-16 14:30:00 UTC.");
        workspace.PreviewCommandText.Should().Contain("would accept stop").And.Contain("the desktop does not send it");
        workspace.PreviewEffects.Should().Equal(
            new InterventionEffectRow("Will not", "Stop does not cancel working orders."),
            new InterventionEffectRow("Will", "The strategy stops generating orders."));
        workspace.WorkingOrdersSummary.Should().Be("Working orders: 1. Read from the order manager.");
        workspace.PositionsSummary.Should().Be("Positions: unknown. The run book could not be read.", "an unread book is not an empty one");
        workspace.ApprovalQueueSummary.Should().Be("Waiting for risk approval: none. No held orders.");
        workspace.PreviewOrders.Single().QuantityText.Should().Be("60 of 100 remaining");
        workspace.PreviewWarnings.Should().ContainSingle();
    }

    [Fact]
    public async Task Preview_RefusedCommand_StatesTheServersReason()
    {
        var client = Substitute.For<IWorkstationTradingOversightApiClient>();
        client.GetInterventionPreviewAsync("momentum", "pause", Arg.Any<CancellationToken>())
            .Returns(ApiResponse<StrategyInterventionPreviewDto>.Ok(Preview("momentum", "pause") with
            {
                CommandAccepted = false,
                CommandRefusal = "The strategy is already paused."
            }));
        var workspace = new TradingOversightWorkspace(client);

        await workspace.PreviewAsync("momentum", StrategyInterventionTokens.ActionPause);

        workspace.PreviewCommandText.Should().Be("The server would refuse pause: The strategy is already paused.");
    }

    [Fact]
    public async Task Preview_ForAnotherStrategyOrAction_IsDiscarded()
    {
        var client = Substitute.For<IWorkstationTradingOversightApiClient>();
        client.GetInterventionPreviewAsync("momentum", "pause", Arg.Any<CancellationToken>())
            .Returns(ApiResponse<StrategyInterventionPreviewDto>.Ok(Preview("momentum", "stop")));
        var workspace = new TradingOversightWorkspace(client);

        await workspace.PreviewAsync("momentum", StrategyInterventionTokens.ActionPause);

        workspace.Preview.Should().BeNull();
        workspace.PreviewEffects.Should().BeEmpty();
        workspace.PreviewHeadline.Should().Contain("different strategy or action");
    }

    [Theory]
    [InlineData(404, "is not registered")]
    [InlineData(503, "not active")]
    [InlineData(403, "permission")]
    public async Task Preview_Failures_AreExplained(int status, string expected)
    {
        var client = Substitute.For<IWorkstationTradingOversightApiClient>();
        client.GetInterventionPreviewAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<StrategyInterventionPreviewDto>.Fail("failed", status));
        var workspace = new TradingOversightWorkspace(client);

        await workspace.PreviewAsync("momentum", StrategyInterventionTokens.ActionPause);

        workspace.PreviewHeadline.Should().Contain(expected);
        workspace.Preview.Should().BeNull();
    }

    [Fact]
    public async Task Preview_UnsupportedAction_SendsNothing()
    {
        var client = Substitute.For<IWorkstationTradingOversightApiClient>();
        var workspace = new TradingOversightWorkspace(client);

        await workspace.PreviewAsync("momentum", "resume");

        await client.DidNotReceive().GetInterventionPreviewAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static StrategyInterventionPreviewDto Preview(string strategyId, string action)
        => new(strategyId, action, Observed, "Running", null, null, true, null,
            new StrategyInterventionWorkingOrdersDto(StrategyInterventionTokens.ObservedEmpty, 0, 0, 0, 0, [], "None."),
            new StrategyInterventionPositionsDto(StrategyInterventionTokens.ObservedEmpty, 0, false, [], "None."),
            new StrategyInterventionAuthorizationDto(StrategyInterventionTokens.NotApplicable, "None."),
            [],
            []);
}
