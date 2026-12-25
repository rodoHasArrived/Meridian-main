using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The approval readiness read for a Backtest -> Paper promotion: it reports every refusal an
/// approval would give, agrees with the approval it previews, and leaves nothing behind.
/// </summary>
public sealed partial class PromotionServiceTests
{
    [Fact]
    public async Task PreviewApproval_EmptyDraft_ListsEveryPaperItemAsUnacknowledgedAndUnevidenced()
    {
        var service = BuildService(out var store, CreateTempRoot());
        var run = await RecordCompletedBacktestAsync(store);

        var readiness = await service.PreviewApprovalAsync(
            new PromotionApprovalRequest(run.RunId, ApprovedBy: "ops", ApprovalReason: "Reviewing."));

        readiness.Found.Should().BeTrue();
        readiness.SourceMode.Should().Be(RunType.Backtest);
        readiness.TargetMode.Should().Be(RunType.Paper);
        readiness.CanApprove.Should().BeFalse();
        readiness.Items.Select(item => item.Item).Should().Equal(
            "DK1_TRUST_PACKET_REVIEWED",
            "RUN_LINEAGE_REVIEWED",
            "PORTFOLIO_LEDGER_CONTINUITY_REVIEWED",
            "RISK_CONTROLS_REVIEWED");
        readiness.Items.Should().OnlyContain(item =>
            !item.Acknowledged && item.Evidence == PromotionReadinessEvidenceState.Missing &&
            item.EvidenceReference == null && !item.Ready);
        readiness.Gates.Should().OnlyContain(gate => gate.Status == PromotionReadinessStatus.Passed,
            "the run itself is promotable; only the reviewer's checklist is outstanding");
    }

    [Fact]
    public async Task PreviewApproval_ReportsEachDefectAgainstItsOwnItem()
    {
        var service = BuildService(out var store, CreateTempRoot());
        var run = await RecordCompletedBacktestAsync(store);

        var readiness = await service.PreviewApprovalAsync(new PromotionApprovalRequest(
            run.RunId,
            ApprovalChecklist: ["dk1 trust packet reviewed", "RUN_LINEAGE_REVIEWED", "RISK_CONTROLS_REVIEWED"],
            EvidenceReferences:
            [
                $"DK1_TRUST_PACKET_REVIEWED:{CanonicalPromotionVaultReference}",
                "RUN_LINEAGE_REVIEWED:",
                "RISK_CONTROLS_REVIEWED:evidence://somewhere-else/not-retained",
                "SOMETHING_ELSE:note"
            ]));

        var items = readiness.Items.ToDictionary(item => item.Item);
        items["DK1_TRUST_PACKET_REVIEWED"].Should().BeEquivalentTo(new
        {
            Acknowledged = true,
            Evidence = PromotionReadinessEvidenceState.Accepted,
            Ready = true
        }, "a checklist entry spelled with spaces is the same item");
        items["RUN_LINEAGE_REVIEWED"].Evidence.Should().Be(PromotionReadinessEvidenceState.Invalid);
        items["RUN_LINEAGE_REVIEWED"].Problems.Should().Equal("must include retained evidence after ':'");
        items["RISK_CONTROLS_REVIEWED"].Evidence.Should().Be(PromotionReadinessEvidenceState.Invalid);
        items["RISK_CONTROLS_REVIEWED"].Problems.Should().Equal($"must match evidence retained on source run {run.RunId}");
        items["PORTFOLIO_LEDGER_CONTINUITY_REVIEWED"].Acknowledged.Should().BeFalse();
        items["PORTFOLIO_LEDGER_CONTINUITY_REVIEWED"].Evidence.Should().Be(PromotionReadinessEvidenceState.Missing);
        readiness.UnusedEvidenceReferences.Should().Equal("SOMETHING_ELSE:note");
        readiness.CanApprove.Should().BeFalse();
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("no-approver")]
    [InlineData("no-reason")]
    [InlineData("empty")]
    [InlineData("checklist-only")]
    [InlineData("evidence-not-retained")]
    [InlineData("seeded")]
    [InlineData("live-authorization-on-paper")]
    [InlineData("run-budget")]
    [InlineData("run-budget-without-loss-limit")]
    [InlineData("deployment-draft-unreadable")]
    [InlineData("deployment-draft-malformed")]
    public async Task PreviewApproval_AgreesWithTheApprovalItPreviews(string draft)
    {
        var service = BuildService(out var store, CreateTempRoot());
        var run = await RecordCompletedBacktestAsync(store, provenance: draft == "seeded" ? "seeded" : null);
        var checklist = PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper);
        var request = draft switch
        {
            "no-approver" => new PromotionApprovalRequest(
                run.RunId, ApprovalReason: "Cleared for paper.", ApprovalChecklist: checklist,
                EvidenceReferences: CreateEvidenceReferences(RunType.Paper)),
            "no-reason" => new PromotionApprovalRequest(
                run.RunId, ApprovedBy: "ops", ApprovalChecklist: checklist,
                EvidenceReferences: CreateEvidenceReferences(RunType.Paper)),
            "empty" => new PromotionApprovalRequest(run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper."),
            "checklist-only" => new PromotionApprovalRequest(
                run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.", ApprovalChecklist: checklist),
            "evidence-not-retained" => new PromotionApprovalRequest(
                run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.", ApprovalChecklist: checklist,
                EvidenceReferences: checklist.Select(item => $"{item}:evidence://evidence-vault/ev-ffffffffffffffffffffffff").ToArray()),
            "run-budget" or "run-budget-without-loss-limit" => new PromotionApprovalRequest(
                run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.", ApprovalChecklist: checklist,
                EvidenceReferences: CreateEvidenceReferences(RunType.Paper))
            {
                RunBudget = new(MaxGrossNotional: 10_000m, MaxLoss: draft == "run-budget" ? 500m : 0m)
            },
            "live-authorization-on-paper" => new PromotionApprovalRequest(
                run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.", ApprovalChecklist: checklist,
                EvidenceReferences: CreateEvidenceReferences(RunType.Paper))
            {
                LiveAuthorization = new StrategyLiveAuthorizationRequest("artifact", ["SPY"], 1_000m, "USD", DateTimeOffset.UtcNow.AddDays(1))
            },
            // This host has no deployment-draft reader, so the approval refuses any cited draft.
            "deployment-draft-unreadable" => new PromotionApprovalRequest(
                run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.", ApprovalChecklist: checklist,
                EvidenceReferences: [.. CreateEvidenceReferences(RunType.Paper), "DEPLOYMENT_DRAFT:deployment-draft/draft-1@1"]),
            "deployment-draft-malformed" => new PromotionApprovalRequest(
                run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.", ApprovalChecklist: checklist,
                EvidenceReferences: [.. CreateEvidenceReferences(RunType.Paper), "NOTE:see deployment-draft/draft-1@1"]),
            _ => new PromotionApprovalRequest(
                run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.", ApprovalChecklist: checklist,
                EvidenceReferences: CreateEvidenceReferences(RunType.Paper))
        };

        var readiness = await service.PreviewApprovalAsync(request);

        (await service.GetPromotionHistoryAsync()).Should().BeEmpty("a readiness read decides nothing");
        (await LoadRunsAsync(store)).Should().ContainSingle("a readiness read creates no target run");

        var approval = await service.ApproveAsync(request);

        if (draft.StartsWith("run-budget", StringComparison.Ordinal))
        {
            approval.Success.Should().Be(draft == "run-budget", approval.Reason);
            if (approval.Success)
            {
                (await store.GetRunByIdAsync(approval.NewRunId!))!.Budget.Should().Be(request.RunBudget);
                (await service.GetPromotionHistoryAsync()).Single().RunBudget.Should().Be(request.RunBudget);
            }
        }

        readiness.CanApprove.Should().Be(approval.Success);
        readiness.CanApprove.Should().Be(draft is "complete" or "run-budget");
        if (!approval.Success)
            readiness.FirstBlocker.Should().Be(approval.Reason);
        else
            readiness.FirstBlocker.Should().BeNull();
    }

    [Fact]
    public async Task PreviewApproval_AfterARejection_ReportsTheEarlierDecision()
    {
        var service = BuildService(out var store, CreateTempRoot());
        var run = await RecordCompletedBacktestAsync(store);
        (await service.RejectAsync(new PromotionRejectionRequest(run.RunId, "Drawdown not understood.", RejectedBy: "ops")))
            .Success.Should().BeTrue();

        var readiness = await service.PreviewApprovalAsync(new PromotionApprovalRequest(
            run.RunId,
            ApprovedBy: "ops",
            ApprovalReason: "Second look.",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
            EvidenceReferences: CreateEvidenceReferences(RunType.Paper)));

        readiness.CanApprove.Should().BeFalse("a complete checklist does not reopen a recorded decision");
        readiness.Items.Should().OnlyContain(item => item.Ready);
        readiness.Gates.Single(gate => gate.Code == PromotionReadinessGateCodes.PriorDecision)
            .Reasons.Should().Equal("Promotion was already rejected: Drawdown not understood.");
        readiness.FirstBlocker.Should().Be("Promotion was already rejected: Drawdown not understood.");
    }

    [Fact]
    public async Task PreviewApproval_AfterAnApproval_ReportsThatNoNewDecisionCanBeMade()
    {
        var service = BuildService(out var store, CreateTempRoot());
        var run = await RecordCompletedBacktestAsync(store);
        var request = new PromotionApprovalRequest(
            run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
            EvidenceReferences: CreateEvidenceReferences(RunType.Paper));
        (await service.ApproveAsync(request)).Success.Should().BeTrue();

        var readiness = await service.PreviewApprovalAsync(request);

        readiness.CanApprove.Should().BeFalse("the decision is already made; there is nothing left to approve");
        readiness.FirstBlocker.Should().Be("Promotion from Backtest to Paper was already approved.");
        (await service.GetPromotionHistoryAsync()).Should().ContainSingle("the read adds no second decision");
    }

    [Fact]
    public async Task PreviewApproval_RunThatCannotBePromoted_StopsAtTheSourceRunWithNoChecklist()
    {
        var service = BuildService(out var store, CreateTempRoot());
        var running = StrategyRunEntry.Start("s1", "Strategy One", RunType.Backtest);
        await store.RecordRunAsync(running);

        var readiness = await service.PreviewApprovalAsync(new PromotionApprovalRequest(running.RunId));

        readiness.Found.Should().BeTrue();
        readiness.TargetMode.Should().BeNull();
        readiness.CanApprove.Should().BeFalse();
        readiness.Items.Should().BeEmpty();
        readiness.Gates.Select(gate => (gate.Code, gate.Status)).Should().Equal(
            (PromotionReadinessGateCodes.ReviewerAndReason, PromotionReadinessStatus.Blocked),
            (PromotionReadinessGateCodes.SourceRun, PromotionReadinessStatus.Blocked));
        readiness.FirstBlocker.Should().Be("Promotion approval requires an approver.",
            "the approval refuses a missing approver before it looks at the run");
    }

    [Fact]
    public async Task PreviewApproval_RunOutsideTheCallersScope_IsNotFoundAndDisclosesNothing()
    {
        var service = BuildService(out var store, CreateTempRoot());
        var run = await RecordCompletedBacktestAsync(store, tenantId: "tenant-a", companyId: "company-a");

        var other = await service.PreviewApprovalAsync(
            new PromotionApprovalRequest(run.RunId), new StrategyRunReadScope("tenant-b", "company-a"));
        var own = await service.PreviewApprovalAsync(
            new PromotionApprovalRequest(run.RunId), new StrategyRunReadScope("tenant-a", "company-a"));

        other.Found.Should().BeFalse();
        other.Gates.Should().BeEmpty();
        other.Items.Should().BeEmpty();
        own.Found.Should().BeTrue();
    }

    [Fact]
    public async Task ARetiredVersion_IsRefusedByEveryPromotionStep_InTheScopeThatRetiredIt()
    {
        var root = CreateTempRoot();
        var store = new StrategyRunStore();
        var theses = new JsonlInvestmentThesisStore(root);
        var service = new PromotionService(store, new BacktestToLivePromoter(),
            new JsonlPromotionRecordStore(Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance),
            NullLogger<PromotionService>.Instance, theses: theses);
        var run = await RecordCompletedBacktestAsync(store, tenantId: "tenant-a", companyId: "company-a");
        var scope = new StrategyRunReadScope("tenant-a", "company-a");
        var request = new PromotionApprovalRequest(
            run.RunId, ApprovedBy: "ops", ApprovalReason: "Cleared for paper.",
            ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
            EvidenceReferences: CreateEvidenceReferences(RunType.Paper));
        async Task<string?> BlockerAsync() => (await service.PreviewApprovalAsync(request, scope)).FirstBlocker;

        await RetireAsync(theses, run.StrategyArtifactId!, "company-b");
        await RetireAsync(theses, "sa1-" + new string('f', 64), "company-a");
        (await BlockerAsync()).Should().BeNull("neither another company's retirement nor another version's counts");

        var path = Path.Combine(root, "strategies", "theses", "theses.jsonl");
        var before = await File.ReadAllTextAsync(path);
        await File.AppendAllTextAsync(path, "{ damaged\n");
        (await BlockerAsync()).Should().BeNull("one damaged line does not stop every promotion");
        await File.AppendAllTextAsync(path, $"{{ damaged {run.StrategyArtifactId}\n");
        (await BlockerAsync()).Should().Contain("could not be read");
        await File.WriteAllTextAsync(path, before);

        await RetireAsync(theses, run.StrategyArtifactId!, "company-a");
        const string Refusal = "This strategy version was retired on 2026-03-02 and cannot be promoted. Promote a new version instead.";
        (await BlockerAsync()).Should().Be(Refusal);
        (await service.EvaluateAsync(run.RunId, scope)).Reason.Should().Be(Refusal);
        var approval = await service.ApproveAsync(request, scope);
        (approval.Success, approval.Reason).Should().Be((false, Refusal));
        (await LoadRunsAsync(store)).Should().ContainSingle("nothing was started");
    }

    private static Task RetireAsync(IInvestmentThesisStore theses, string artifactId, string companyId)
    {
        var at = new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero);
        var id = Guid.NewGuid().ToString("N");
        return theses.AppendAsync(id, _ => new StoredInvestmentThesisEvent(
            id, 1, InvestmentThesisEventKinds.Retired, "tenant-a", companyId, "analyst", at,
            Retirement: new StrategyRetirementDto("r", "c", "s1", "Strategy One", artifactId, null, 1,
                new InvestmentThesisConclusionDto("tc", "not-supported", "Costs.", 1, "fp", 1, 1, "analyst", at),
                "Costs.", null, null, null, [], null, "analyst", at)));
    }

    private static async Task<StrategyRunEntry> RecordCompletedBacktestAsync(
        StrategyRunStore store, string? provenance = null, string? tenantId = null, string? companyId = null)
    {
        var run = (StrategyRunEntry.Start("s1", "Strategy One", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            RetainedEvidenceReferences = CreateRetainedEvidenceReferences(RunType.Paper),
            DataProvenanceToken = provenance
        }).AsTestedRevision();
        if (tenantId is not null)
            run = WithScope(run, tenantId, companyId!);
        run = WithCanonicalInputHash(run);
        await store.RecordRunAsync(run);
        return run;
    }
}
