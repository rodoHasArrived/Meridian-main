using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The approval readiness read for a Paper -> Live promotion. A refused live approval retains a
/// blocked-promotion audit entry; the read that previews it must retain none.
/// </summary>
public sealed partial class PromotionServiceLiveGovernanceTests
{
    [Fact]
    public async Task PreviewApproval_LiveTarget_ListsAllFifteenItemsTheApprovalRequires()
    {
        var (service, _, _, run, _) = await BuildLiveReadinessScenarioAsync();

        var readiness = await service.PreviewApprovalAsync(new PromotionApprovalRequest(run.RunId));

        readiness.TargetMode.Should().Be(RunType.Live);
        readiness.Items.Select(item => item.Item).Should().Equal(
            "DK1_TRUST_PACKET_REVIEWED",
            "RUN_LINEAGE_REVIEWED",
            "PORTFOLIO_LEDGER_CONTINUITY_REVIEWED",
            "RISK_CONTROLS_REVIEWED",
            "PAPER_VALIDATION_REVIEWED",
            "RECONCILIATION_EVIDENCE_REVIEWED",
            "BROKER_EXECUTION_RECONCILIATION_REVIEWED",
            "ACCOUNTING_RECORDS_REVIEWED",
            "GOVERNED_REPORTING_REVIEWED",
            "GOVERNANCE_SIGNOFF_REVIEWED",
            "EXCEPTION_HANDLING_REVIEWED",
            "ROLLBACK_KILL_SWITCH_REVIEWED",
            "AUDIT_RETENTION_REVIEWED",
            "LIVE_OVERRIDE_REVIEWED",
            "PAPER_EXECUTION_MODEL_REVIEWED");
        readiness.CanApprove.Should().BeFalse();
    }

    [Fact]
    public async Task PreviewApproval_LiveTarget_NamesTheOverrideAndExecutionModelDefectsWithoutAuditing()
    {
        var (service, _, auditTrail, run, manualOverride) = await BuildLiveReadinessScenarioAsync();
        var auditBefore = (await auditTrail.GetAllAsync()).Count;
        var evidence = CreateLiveEvidenceReferences(manualOverride.OverrideId)
            .Select(reference => reference.StartsWith(PromotionApprovalChecklist.PaperExecutionModelReviewed, StringComparison.Ordinal)
                ? $"{PromotionApprovalChecklist.PaperExecutionModelReviewed}:reviewed the paper fills"
                : reference.StartsWith(PromotionApprovalChecklist.LiveOverrideReviewed, StringComparison.Ordinal)
                    ? $"{PromotionApprovalChecklist.LiveOverrideReviewed}:manual-override/some-other-override"
                    : reference)
            .ToArray();
        var request = new PromotionApprovalRequest(
            run.RunId,
            ApprovedBy: "ops",
            ApprovalReason: "Ready for live capital",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Live),
            EvidenceReferences: evidence,
            ManualOverrideId: manualOverride.OverrideId);

        var readiness = await service.PreviewApprovalAsync(request);

        var items = readiness.Items.ToDictionary(item => item.Item);
        items[PromotionApprovalChecklist.PaperExecutionModelReviewed].Problems.Should().Equal(
            "must record the paper matching and cost model versions (paper-match/<n>+paper-cost/<n>)");
        items[PromotionApprovalChecklist.LiveOverrideReviewed].Problems.Should().Equal(
            $"must reference active manual override {manualOverride.OverrideId}");
        readiness.Items.Count(item => item.Ready).Should().Be(13);
        readiness.Gates.Should().OnlyContain(gate => gate.Status == PromotionReadinessStatus.Passed,
            "the override is active; only two evidence references are wrong");
        readiness.CanApprove.Should().BeFalse();
        (await auditTrail.GetAllAsync()).Should().HaveCount(auditBefore, "a readiness read is not an approval attempt");

        var approval = await service.ApproveAsync(request);

        approval.Success.Should().BeFalse();
        approval.Reason.Should().Be(readiness.FirstBlocker);
        (await auditTrail.GetAllAsync()).Should().HaveCount(auditBefore + 1,
            "the refused approval itself is what the audit trail retains");
    }

    [Fact]
    public async Task PreviewApproval_LiveTarget_WithoutAnOverride_BlocksOnPolicyAndExecutionControls()
    {
        var (service, _, _, run, _) = await BuildLiveReadinessScenarioAsync(createOverride: false);

        var request = new PromotionApprovalRequest(
            run.RunId,
            ApprovedBy: "ops",
            ApprovalReason: "Ready for live capital",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Live),
            EvidenceReferences: CreateLiveEvidenceReferences("OVR-NOT-ISSUED"));
        var readiness = await service.PreviewApprovalAsync(request);
        (await service.ApproveAsync(request)).Reason.Should().Be(readiness.FirstBlocker,
            "the read names the refusal the live approval gives first");

        readiness.CanApprove.Should().BeFalse();
        readiness.Gates.Single(gate => gate.Code == PromotionReadinessGateCodes.ExecutionControls)
            .Reasons.Should().Equal("Paper -> Live promotion requires an active AllowLivePromotion manual override.");
        readiness.Gates.Single(gate => gate.Code == PromotionReadinessGateCodes.PromotionPolicy)
            .Status.Should().Be(PromotionReadinessStatus.Blocked);
        readiness.Items.Single(item => item.Item == PromotionApprovalChecklist.LiveOverrideReviewed)
            .Problems.Should().Equal("requires an active manual override id");
    }

    [Fact]
    public async Task PreviewApproval_LiveTarget_CompleteDraft_IsReadyAndStillGrantsNothing()
    {
        var (service, store, auditTrail, run, manualOverride) = await BuildLiveReadinessScenarioAsync();
        var auditBefore = (await auditTrail.GetAllAsync()).Count;
        var request = new PromotionApprovalRequest(
            run.RunId,
            ApprovedBy: "ops",
            ApprovalReason: "Ready for live capital",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Live),
            EvidenceReferences: CreateLiveEvidenceReferences(manualOverride.OverrideId),
            ManualOverrideId: manualOverride.OverrideId);

        var readiness = await service.PreviewApprovalAsync(request);

        readiness.CanApprove.Should().BeTrue();
        readiness.FirstBlocker.Should().BeNull();
        readiness.Items.Should().HaveCount(15).And.OnlyContain(item => item.Ready);
        (await service.GetPromotionHistoryAsync()).Should().BeEmpty("ready is not approved");
        var runs = new List<StrategyRunEntry>();
        await foreach (var retained in store.GetAllRunsAsync())
            runs.Add(retained);
        runs.Should().ContainSingle("no live run exists until an approval creates it");
        (await auditTrail.GetAllAsync()).Should().HaveCount(auditBefore);

        (await service.ApproveAsync(request)).Success.Should().BeTrue("the approval the read previewed is accepted");
    }

    private static async Task<(PromotionService Service, StrategyRunStore Store, ExecutionAuditTrailService Audit,
        StrategyRunEntry Run, ExecutionManualOverride Override)> BuildLiveReadinessScenarioAsync(bool createOverride = true)
    {
        var tempRoot = CreateTempRoot();
        var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(tempRoot, "audit")),
            NullLogger<ExecutionAuditTrailService>.Instance);
        var controls = new ExecutionOperatorControlService(
            new ExecutionOperatorControlOptions(Path.Combine(tempRoot, "controls")),
            NullLogger<ExecutionOperatorControlService>.Instance,
            auditTrail);
        var service = BuildService(
            out var store,
            controls,
            auditTrail,
            new BrokerageConfiguration { Gateway = "alpaca", LiveExecutionEnabled = true });
        var run = (StrategyRunEntry.Start("s-live", "Strategy Live", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            WalkForwardEvidence = PassingWalkForwardEvidence()
        }).AsTestedRevision();
        await store.RecordRunAsync(run);
        var manualOverride = createOverride
            ? await controls.CreateManualOverrideAsync(new ManualOverrideRequest(
                Kind: ExecutionManualOverrideKinds.AllowLivePromotion,
                Reason: "Ready for live capital",
                CreatedBy: "ops",
                StrategyId: run.StrategyId,
                RunId: run.RunId))
            : null;
        return (service, store, auditTrail, run, manualOverride!);
    }
}
