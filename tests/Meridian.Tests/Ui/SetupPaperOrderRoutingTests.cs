using FluentAssertions;
using Meridian.Application.Setup;
using Meridian.Contracts.Api;
using Meridian.Contracts.Lifecycle;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Setup calls paper trading ready only when the host's own order gate would accept a simulated
/// order. The gateway's name and a tested broker connection are not evidence of that.
/// </summary>
public sealed class SetupPaperOrderRoutingTests
{
    [Theory]
    // The configuration Meridian ships with: every paper order is refused.
    [InlineData("paper", false, false, SetupPaperOrderState.PaperOrdersDisabled, SetupPrerequisiteStatus.NotConfigured)]
    [InlineData("paper", false, true, SetupPaperOrderState.Admitted, SetupPrerequisiteStatus.Satisfied)]
    [InlineData("paper", true, true, SetupPaperOrderState.LiveSwitchOn, SetupPrerequisiteStatus.Invalid)]
    [InlineData(" ", false, true, SetupPaperOrderState.Admitted, SetupPrerequisiteStatus.Satisfied)]
    [InlineData("alpaca", false, true, SetupPaperOrderState.GatewayMismatch, SetupPrerequisiteStatus.Invalid)]
    public async Task PaperTrading_MatchesTheGateAnswerForTheGatewayTheHostComposes(
        string gateway, bool live, bool paperOrders, SetupPaperOrderState state, SetupPrerequisiteStatus expected)
    {
        await using var host = Compose(gateway, live, paperOrders);
        var configuration = host.GetRequiredService<BrokerageConfiguration>();
        var active = host.GetRequiredService<IExecutionGateway>();

        var evidence = SetupBrokerageEvidence.FromGateway(configuration, active);

        evidence.PaperOrders!.State.Should().Be(state);
        // The same call order submission makes.
        var decision = BrokerageOrderPlacementGate.Evaluate(configuration, active.GatewayId);
        (state == SetupPaperOrderState.Admitted).Should().Be(decision.IsAllowed);
        evidence.PaperOrders.Refusal.Should().Be(decision.RejectReason);
        SetupBrokerageEvidence.FromConfiguration(configuration).Should().Be(evidence,
            "the offline assessment predicts the gateway a host would compose");

        var plan = Build(evidence);
        var routing = plan.Prerequisites.Single(item => item.Id == "paper-order-routing");
        routing.Status.Should().Be(expected);
        var paper = plan.Capabilities.Single(item => item.Id == "paper-execution");
        (paper.Status == SetupCapabilityStatus.Ready).Should().Be(decision.IsAllowed);
        if (!decision.IsAllowed)
        {
            routing.Detail.Should().Contain(decision.RejectReason);
            routing.Remediation!.ConfigurationKeys.Should().NotBeEmpty();
            paper.FirstUseRoute.Should().BeNull();
            plan.Plan.Should().Contain(step => step.PrerequisiteId == "paper-order-routing");
        }
    }

    [Fact]
    public void HostRoutedToAVerifiedBroker_IsNeverCalledPaperTrading()
    {
        var configuration = new BrokerageConfiguration { Gateway = "alpaca", LiveExecutionEnabled = true };
        var verified = new SetupProviderEvidence("alpaca", "Alpaca", ProviderReadinessStatusDto.Ready,
            ProviderCredentialStateDto.Verified, ProviderVerificationStateDto.Verified, DateTimeOffset.UnixEpoch);

        var plan = Build(SetupBrokerageEvidence.FromConfiguration(configuration), verified);

        plan.Prerequisites.Single(item => item.Id == "brokerage-gateway").Status.Should().Be(SetupPrerequisiteStatus.Satisfied);
        var paper = plan.Capabilities.Single(item => item.Id == "paper-execution");
        SetupAssistantPlanner.IsBlocking(paper.Status).Should().BeTrue("orders on this host reach a broker account");
        plan.Prerequisites.Single(item => item.Id == "paper-order-routing").Detail.Should().Contain("does not simulate them");
        plan.Capabilities.Single(item => item.Id == "live-execution").Status.Should().Be(SetupCapabilityStatus.RestrictedByAuthorization);

        var page = SetupAssistantPlanner.BuildPage("/trading", ["paper-execution"], Evidence(SetupBrokerageEvidence.FromConfiguration(configuration), verified), DateTimeOffset.UnixEpoch);
        page.Capabilities.Single().NeedsAttention.Should().BeTrue("the trading page must say orders are not simulated");
    }

    [Fact]
    public void SimulatedBrokerGatewayWithLiveExecutionOn_NamesEveryKeyThatMustChange()
    {
        // An Interactive Brokers build that simulates: turning live execution off alone leaves a mismatch.
        var evidence = new SetupBrokerageEvidence("ib", true, new(SetupPaperOrderState.LiveSwitchOn, "refused"));

        var remediation = Build(evidence).Prerequisites.Single(item => item.Id == "paper-order-routing").Remediation!;

        remediation.ConfigurationKeys.Should().Equal(
            SetupBrokerageEvidence.GatewayKey, SetupBrokerageEvidence.LiveExecutionKey, SetupBrokerageEvidence.PaperOrdersKey);
        remediation.Summary.Should().Contain("Gateway to paper");
        var followed = SetupBrokerageEvidence.FromConfiguration(new BrokerageConfiguration
        {
            Gateway = "paper",
            LiveExecutionEnabled = false,
            BrokerFlows = { ["paper"] = new BrokerFlowFlags { PaperOrderFlowEnabled = true } }
        });
        followed.PaperOrders!.State.Should().Be(SetupPaperOrderState.Admitted, "following the step must make paper trading work");
    }

    [Fact]
    public void GateThatCannotBeAsked_IsUnverified_NotReady()
    {
        var evidence = SetupBrokerageEvidence.FromGateway(new BrokerageConfiguration(), gateway: null);

        evidence.PaperOrders.Should().BeNull();
        Build(evidence).Capabilities.Single(item => item.Id == "paper-execution").Status.Should().Be(SetupCapabilityStatus.Unverified);
    }

    private static ServiceProvider Compose(string gateway, bool live, bool paperOrders)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBrokerageExecution(config =>
        {
            config.Gateway = gateway;
            config.LiveExecutionEnabled = live;
            config.BrokerFlows[string.IsNullOrWhiteSpace(gateway) ? "paper" : gateway] = new BrokerFlowFlags { PaperOrderFlowEnabled = paperOrders };
        });
        return services.BuildServiceProvider();
    }

    private static SetupAssistantPlanDto Build(SetupBrokerageEvidence brokerage, SetupProviderEvidence? provider = null) =>
        SetupAssistantPlanner.Build(Evidence(brokerage, provider),
            SetupAssistantProgress.Empty with { ProfileId = "trading-execution" }, DateTimeOffset.UnixEpoch);

    private static SetupAssistantEvidence Evidence(SetupBrokerageEvidence brokerage, SetupProviderEvidence? provider) => new(
        new SetupEnvironmentDto("test", "linux", ".NET", "/tmp/appsettings.json", true, "/tmp/data", true, 10_000_000_000, "none", "synthetic", false, []),
        new Dictionary<string, SetupLifecycleCheckEvidence> { ["data-root"] = new(LifecycleCheckStatus.Passing, "ok") },
        null, [], null, "synthetic", brokerage, BrokerageProvider: provider);
}
