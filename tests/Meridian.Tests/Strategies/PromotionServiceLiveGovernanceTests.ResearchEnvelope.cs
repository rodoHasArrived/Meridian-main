using FluentAssertions;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A paper-to-live approval reads its envelope on the backtest the paper run descends from.
/// </summary>
public sealed partial class PromotionServiceLiveGovernanceTests
{
    private static readonly PromotionCoolingOffOptions NoCoolingOff = new() { LivePeriod = TimeSpan.Zero };

    [Fact]
    public async Task ApproveAsync_PaperToLive_RecordsTheEnvelopeOfTheBacktestItDescendsFrom()
    {
        string? backtestId = null;
        var (service, _, _, request) = await ArrangeLiveApprovalAsync(NoCoolingOff, TimeSpan.Zero, async store =>
        {
            var backtest = ResearchBacktest(PromotionTestEvidence.ArtifactId);
            await store.RecordRunAsync(backtest);
            return backtestId = backtest.RunId;
        });

        var result = await service.ApproveAsync(request);

        result.Success.Should().BeTrue(result.Reason);
        var envelope = (await service.GetPromotionHistoryAsync()).Single().ExpectedBehaviour;
        envelope.Should().NotBeNull();
        envelope!.Basis.Should().Be(ExpectedBehaviourEnvelopeBasis.InSampleBacktest);
        envelope.SourceRunIds.Should().Equal(backtestId);
        envelope.TradeCount.Should().Be(30, "the paper run's own figures are not the research");
    }

    [Fact]
    public async Task ApproveAsync_PaperToLive_WhoseParentIsAnotherRevision_RecordsNoEnvelope()
    {
        var (service, _, _, request) = await ArrangeLiveApprovalAsync(NoCoolingOff, TimeSpan.Zero, async store =>
        {
            var backtest = ResearchBacktest("sa1-" + new string('f', 64));
            await store.RecordRunAsync(backtest);
            return backtest.RunId;
        });

        var result = await service.ApproveAsync(request);

        result.Success.Should().BeTrue(result.Reason);
        (await service.GetPromotionHistoryAsync()).Single().ExpectedBehaviour
            .Should().BeNull("research of another revision says nothing about this one");
    }

    private static StrategyRunEntry ResearchBacktest(string artifactId) =>
        (StrategyRunEntry.Start("s-cooling", "Strategy Cooling", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = PromotionServiceTests.RoundTripResult(trades: 30, winningEvery: 3)
        }).WithStrategyArtifact(artifactId);
}
