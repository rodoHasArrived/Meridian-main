using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed partial class PromotionServiceLiveGovernanceTests
{
    [Fact]
    public async Task ApproveAsync_LiveWithinCoolingOff_RefusesWithCodeAndTimeRemaining()
    {
        var (service, store, run, request) = await ArrangeLiveApprovalAsync(
            new PromotionCoolingOffOptions { LivePeriod = TimeSpan.FromHours(24) }, paperRunAge: TimeSpan.FromHours(2));

        var evaluation = await service.EvaluateAsync(run.RunId);
        var readiness = await service.PreviewApprovalAsync(request);
        var result = await service.ApproveAsync(request);

        evaluation.CoolingOff.Should().NotBeNull();
        evaluation.CoolingOff!.IsActive.Should().BeTrue();
        evaluation.CoolingOff.Remaining.Should().BeCloseTo(TimeSpan.FromHours(22), TimeSpan.FromMinutes(5));
        evaluation.ApprovalBlockers.Should().Contain(blocker => blocker.Code == PromotionCoolingOff.BlockerCode);
        readiness.CanApprove.Should().BeFalse();
        readiness.Gates.Should().Contain(gate =>
            gate.Code == PromotionReadinessGateCodes.CoolingOff && gate.Status == PromotionReadinessStatus.Blocked);
        readiness.FirstBlocker.Should().StartWith(PromotionCoolingOff.BlockerCode);
        result.Success.Should().BeFalse();
        result.BlockerCode.Should().Be(PromotionCoolingOff.BlockerCode);
        result.Reason.Should().Contain("remaining");
        (await service.GetPromotionHistoryAsync()).Should().BeEmpty();
        (await LoadRunsAsync(store)).Should().ContainSingle("no live target run may be created while the wait runs");
    }

    [Fact]
    public async Task ApproveAsync_LiveAfterCoolingOff_Approves()
    {
        var (service, _, _, request) = await ArrangeLiveApprovalAsync(
            new PromotionCoolingOffOptions { LivePeriod = TimeSpan.FromHours(24) }, paperRunAge: TimeSpan.FromHours(30));

        var result = await service.ApproveAsync(request);

        result.Success.Should().BeTrue(result.Reason);
        result.BlockerCode.Should().BeNull();
    }

    [Fact]
    public async Task ApproveAsync_LiveCoolingOff_ReadsTheEarliestRunOfTheSameArtifact()
    {
        var (service, store, run, request) = await ArrangeLiveApprovalAsync(
            new PromotionCoolingOffOptions { LivePeriod = TimeSpan.FromHours(24) }, paperRunAge: TimeSpan.FromHours(1));
        // The revision was first backtested three days ago; the paper run started an hour ago.
        await store.RecordRunAsync(StrategyRunEntry.Start(run.StrategyId, run.StrategyName, RunType.Backtest) with
        {
            StartedAt = DateTimeOffset.UtcNow.AddDays(-3),
            StrategyArtifactId = run.StrategyArtifactId
        });
        // A run of another revision does not count, however old.
        await store.RecordRunAsync(StrategyRunEntry.Start(run.StrategyId, run.StrategyName, RunType.Backtest) with
        {
            StartedAt = DateTimeOffset.UtcNow.AddDays(-30),
            StrategyArtifactId = "sa1-" + new string('e', 64)
        });

        var evaluation = await service.EvaluateAsync(run.RunId);
        var result = await service.ApproveAsync(request);

        evaluation.CoolingOff!.RevisionFirstSeenAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(-3), TimeSpan.FromMinutes(1));
        evaluation.CoolingOff.IsActive.Should().BeFalse();
        result.Success.Should().BeTrue(result.Reason);
    }

    [Fact]
    public async Task ApproveAsync_LiveWithCoolingOffDisabled_ApprovesAFreshRevision()
    {
        var (service, _, run, request) = await ArrangeLiveApprovalAsync(
            new PromotionCoolingOffOptions { LivePeriod = TimeSpan.Zero }, paperRunAge: TimeSpan.Zero);

        var evaluation = await service.EvaluateAsync(run.RunId);
        var result = await service.ApproveAsync(request);

        evaluation.CoolingOff.Should().BeNull();
        result.Success.Should().BeTrue(result.Reason);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(24 * 91)]
    public void PromotionService_WithOutOfRangeCoolingOff_FailsAtConstruction(int hours)
    {
        var act = () => BuildService(out _, coolingOff: new PromotionCoolingOffOptions { LivePeriod = TimeSpan.FromHours(hours) });

        act.Should().Throw<ArgumentException>().WithMessage($"*{PromotionCoolingOffOptions.SectionKey}*");
    }

    private static async Task<(PromotionService Service, StrategyRunStore Store, StrategyRunEntry Run, PromotionApprovalRequest Request)>
        ArrangeLiveApprovalAsync(
            PromotionCoolingOffOptions coolingOff,
            TimeSpan paperRunAge,
            Func<StrategyRunStore, Task<string?>>? recordParent = null,
            IStrategyRetirementStore? retirements = null)
    {
        var controls = new ExecutionOperatorControlService(
            new ExecutionOperatorControlOptions(Path.Combine(CreateTempRoot(), "controls")),
            NullLogger<ExecutionOperatorControlService>.Instance);
        var service = BuildService(
            out var store,
            controls,
            auditTrail: null,
            new BrokerageConfiguration { Gateway = "alpaca", LiveExecutionEnabled = true },
            coolingOff: coolingOff,
            retirements: retirements);
        var parentRunId = recordParent is null ? null : await recordParent(store);

        var run = (StrategyRunEntry.Start("s-cooling", "Strategy Cooling", RunType.Paper) with
        {
            ParentRunId = parentRunId,
            StartedAt = DateTimeOffset.UtcNow - paperRunAge,
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            WalkForwardEvidence = PassingWalkForwardEvidence()
        }).AsTestedRevision();
        await store.RecordRunAsync(run);

        var manualOverride = await controls.CreateManualOverrideAsync(new ManualOverrideRequest(
            Kind: ExecutionManualOverrideKinds.AllowLivePromotion,
            Reason: "Ready for live capital",
            CreatedBy: "ops",
            StrategyId: run.StrategyId,
            RunId: run.RunId));
        var request = new PromotionApprovalRequest(
            RunId: run.RunId,
            ApprovedBy: "ops",
            ApprovalReason: "Ready for live capital",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Live),
            EvidenceReferences: CreateLiveEvidenceReferences(manualOverride.OverrideId),
            ManualOverrideId: manualOverride.OverrideId);
        return (service, store, run, request);
    }

    private static async Task<IReadOnlyList<StrategyRunEntry>> LoadRunsAsync(StrategyRunStore store)
    {
        var runs = new List<StrategyRunEntry>();
        await foreach (var run in store.GetAllRunsAsync())
            runs.Add(run);
        return runs;
    }
}
