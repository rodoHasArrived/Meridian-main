using FluentAssertions;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A paper-to-live approval reads its envelope on the backtest the paper run descends from, and a
/// retired paper run is never approved for live.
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

    [Fact]
    public async Task ApproveAsync_RetiredPaperRun_IsRefusedWithRunRetiredEverywhere()
    {
        var retirements = new JsonlStrategyRetirementStore(CreateTempRoot());
        var (service, store, run, request) = await ArrangeLiveApprovalAsync(NoCoolingOff, TimeSpan.Zero, retirements: retirements);
        var before = await service.EvaluateAsync(run.RunId);
        await retirements.AppendAsync(run.RunId, _ => PostMortem(run));

        var evaluation = await service.EvaluateAsync(run.RunId);
        var readiness = await service.PreviewApprovalAsync(request);
        var result = await service.ApproveAsync(request);

        before.ApprovalBlockers.Should().NotContain(blocker => blocker.Code == PromotionApprovalBlockerCodes.RunRetired);
        evaluation.ApprovalBlockers.Should().Contain(blocker => blocker.Code == PromotionApprovalBlockerCodes.RunRetired);
        readiness.CanApprove.Should().BeFalse();
        readiness.Gates.Should().Contain(gate =>
            gate.Code == PromotionReadinessGateCodes.RunRetired && gate.Status == PromotionReadinessStatus.Blocked);
        readiness.FirstBlocker.Should().StartWith(PromotionApprovalBlockerCodes.RunRetired);
        result.Success.Should().BeFalse();
        result.BlockerCode.Should().Be(PromotionApprovalBlockerCodes.RunRetired);
        result.Reason.Should().Contain(StrategyRetirementReasons.Decay);
        (await service.GetPromotionHistoryAsync()).Should().BeEmpty();
        (await LoadRunsAsync(store)).Should().ContainSingle("no live target run may be created for a retired run");
    }

    [Fact]
    public async Task PreviewApprovalAsync_WithoutARetirementStore_ShowsNoRetirementGate()
    {
        var (service, _, _, request) = await ArrangeLiveApprovalAsync(NoCoolingOff, TimeSpan.Zero);

        var readiness = await service.PreviewApprovalAsync(request);

        readiness.Gates.Should().NotContain(gate => gate.Code == PromotionReadinessGateCodes.RunRetired);
    }

    private static StrategyRunEntry ResearchBacktest(string artifactId) =>
        (StrategyRunEntry.Start("s-cooling", "Strategy Cooling", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = PromotionServiceTests.RoundTripResult(trades: 30, winningEvery: 3)
        }).WithStrategyArtifact(artifactId);

    private static StrategyRunPostMortem PostMortem(StrategyRunEntry run) => new(
        "pm-test", run.RunId, run.StrategyId, run.StrategyName, run.RunType.ToString(), run.StrategyArtifactId,
        null, null, StrategyRetirementReasons.Decay, "Hit rate halved.", "ops", DateTimeOffset.UtcNow,
        StoppedByRetirement: false, StopOperationId: null, Theses: [], ExpectedBehaviour: null,
        new StrategyRunRealizedSummary(run.StartedAt, run.EndedAt, null, null, null, null, null, 0, null));
}
