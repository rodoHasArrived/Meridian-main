using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

public sealed partial class SecurityMasterWorkbenchCommandServiceTests
{
    [Fact]
    public async Task Recovery_CannotSubstituteTheRetryingOperatorForAMissingDecisionReviewer()
    {
        var workflow = Guid.NewGuid();
        var harness = new Harness(currentVersion: 4);
        var id = await harness.SeedRevisionAsync(SecurityMasterRevisionStateDto.Submitted, workflowId: workflow);
        harness.Workflow.ApproveWorkflowAsync(workflow, Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(new OperationsTransitionResultDto(false, "ALREADY_APPROVED", "Existing decision.", null, [], []));
        harness.Workflow.GetAsync(workflow, Arg.Any<CancellationToken>())
            .Returns(BuildWorkflowDto(workflow, OperationsApprovalStateDto.Approved) with
            {
                Purpose = OperationsWorkflowPurposeDto.SecurityMasterRevision,
                SubjectRevisionId = id,
                SubjectMaker = (await harness.Revisions.GetAsync(id))!.DraftedBy
            });
        await FluentActions.Invoking(() => harness.Service.ApproveRevisionAsync(new(SecurityId, id, workflow, 5,
            "recovery", "recovery", "Retry", "ignored"))).Should().ThrowAsync<SecurityMasterRevisionStateException>()
            .WithMessage("*attributable approval*");
        (await harness.Revisions.GetAsync(id))!.State.Should().Be(SecurityMasterRevisionStateDto.Submitted);
    }

    [Fact]
    public async Task Discard_WaitingForSubmission_SeesTheWorkflowEvenIfTheRevisionBindingRollsBack()
    {
        var harness = new Harness(currentVersion: 2);
        var id = await harness.SeedRevisionAsync(SecurityMasterRevisionStateDto.Draft);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<OperationsTransitionResultDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Workflow.SubmitForApprovalAsync(id, Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(_ => { entered.SetResult(); return result.Task; });
        var submission = harness.Service.SubmitForApprovalAsync(new(SecurityId, id, "ops.analyst", "Checked", null,
            id, 2, "ops.reviewer"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var discard = harness.Service.DiscardRevisionAsync(new(SecurityId, id, "ops.analyst"));
        discard.IsCompleted.Should().BeFalse();

        // The gate saved the submission while the second caller was waiting to discard the draft.
        harness.Workflow.GetAsync(id, Arg.Any<CancellationToken>())
            .Returns(BuildWorkflowDto(id, OperationsApprovalStateDto.Submitted, "ops.reviewer") with
            {
                Purpose = OperationsWorkflowPurposeDto.SecurityMasterRevision,
                SubjectRevisionId = id
            });
        result.SetException(new InvalidOperationException("Lost response"));
        await FluentActions.Invoking(() => submission).Should().ThrowAsync<InvalidOperationException>().WithMessage("Lost response");
        await FluentActions.Invoking(() => discard).Should().ThrowAsync<SecurityMasterRevisionStateException>().WithMessage("*interrupted*");
        (await harness.Revisions.GetAsync(id))!.State.Should().Be(SecurityMasterRevisionStateDto.Draft);
    }

    [Fact]
    public async Task ProviderAdoption_PreservesTheFundAndRankingThroughInstitutionalSubmission()
    {
        var harness = new Harness(currentVersion: 3, governanceRequirements: GovernanceRequirementsFor.Institutional(true));
        harness.SetPassportAssetClass("Bond");
        harness.SetProjectionAssetTerms("Bond", new { issueDate = "2026-01-01", maturity = "2030-01-01", par = 100m });
        var sources = BuildAssessment("source-a", "source-b");
        var assessment = sources with
        {
            Conflict = sources.Conflict with
            {
                ConflictKind = SecurityMasterConflictKinds.EconomicTermMismatch,
                FieldPath = "EconomicTerms.par",
                ValueA = "100",
                ValueB = "200"
            },
            CurrentWinningValue = "100",
            ChallengerValue = "200"
        };
        var snapshot = new SecurityMasterTrustSnapshotDto(SecurityId, null!, null!, null!, null!, [],
            [assessment], null!, [], [], [], DateTimeOffset.UtcNow);
        harness.QueryService.GetTrustSnapshotAsync(SecurityId, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        harness.Policy.Evaluate(assessment, Arg.Any<IReadOnlyList<InstrumentPassportProviderConfidenceDto>>())
            .Returns(new SecurityMasterConflictAuthorityDecision("source-b", "priority", "Most recent filing", false));
        var choice = new ResolveSourceConflictRequest(SecurityId, assessment.Conflict.ConflictId, 3, "source-b", "maker", "Checked notice");
        await FluentActions.Invoking(() => harness.Service.ResolveSourceConflictAsync(choice))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*fund profile*");
        (await harness.Revisions.ListBySecurityAsync(SecurityId)).Should().BeEmpty();
        var outcome = await harness.Service.ResolveSourceConflictAsync(choice with { FundProfileId = "review-fund" });
        var draft = (await harness.Revisions.GetAsync(outcome.PendingRevisionId!.Value))!;
        draft.FundProfileId.Should().Be("review-fund");
        draft.CandidateDecision.Should().Be(new SecurityMasterCandidateDecision(assessment.Conflict.ConflictId,
            "source-b", "source-b", "priority", "Most recent filing", false, "Checked notice"));
        var id = Guid.NewGuid();
        harness.Workflow.SubmitForApprovalAsync(id, Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(SuccessTransition(4));
        var submitted = await harness.Service.SubmitForApprovalAsync(new(SecurityId, draft.RevisionId, "maker",
            "Review retained choice", "review-fund", id, 3, "checker"));
        submitted.State.Should().Be(SecurityMasterRevisionStateDto.Submitted);
        (await harness.Revisions.GetAsync(draft.RevisionId))!.FundProfileId.Should().Be("review-fund");
    }
}
