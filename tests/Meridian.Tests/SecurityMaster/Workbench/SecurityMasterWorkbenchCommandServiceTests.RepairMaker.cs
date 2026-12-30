using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.OperationsContinuity;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

public sealed partial class SecurityMasterWorkbenchCommandServiceTests
{
    [Fact]
    public async Task RepairSubmit_RefusesOriginalMakerAsReviewerEvenWhenOrdinaryIndependentReviewIsOff()
    {
        var harness = new Harness(currentVersion: 3, workbenchOptions: IndependentReview(false));
        harness.SetPassportAssetClass("CertificateOfDeposit");
        harness.SetProjectionAssetTerms("CertificateOfDeposit", new
        {
            schemaVersion = 1,
            termsFormat = SecurityTermsFormats.Flat,
            assetClassTermsVersion = SecurityAssetClassCatalog.GetTermsVersion("CertificateOfDeposit"),
            issuerName = "Synthetic issuer",
            maturity = "2027-11-14",
            issueDate = "2026-11-14",
            couponRate = 5.25m,
            principal = 1000m,
            paymentFrequency = "AtMaturity",
            dayCount = "Actual365Fixed"
        });
        var draft = await harness.Revisions.CreateDraftAsync(SecurityId, "maker", "assetSpecificTerms.rateUnit",
            DateTimeOffset.UtcNow, "Repair vendor unit", null, new("Percent"), new(3, "{}"),
            context: new SecurityMasterRevisionDraftContext(Guid.NewGuid(), "retained-evidence", new string('a', 64)));
        await harness.Service.Invoking(service => service.SubmitForApprovalAsync(
            Submit(draft.RevisionId, Guid.NewGuid(), submitter: "delegate", reviewer: "MAKER")))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*drafted the revision*");
        _ = harness.Workflow.DidNotReceive().SubmitForApprovalAsync(Arg.Any<Guid>(),
            Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Approval_RefusesOriginalMakerAfterDelegatedSubmissionAndReviewerReassignment()
    {
        var harness = new Harness(currentVersion: 2, workbenchOptions: IndependentReview(true));
        var workflowId = Guid.NewGuid();
        var draft = await harness.Revisions.CreateDraftAsync(SecurityId, "maker");
        await harness.Revisions.TransitionAsync(draft.RevisionId, SecurityMasterRevisionStateDto.Draft,
            SecurityMasterRevisionStateDto.Submitted, "delegate", workflowId);
        await harness.Service.Invoking(service => service.ApproveRevisionAsync(
            Approve(draft.RevisionId, workflowId, approver: "MAKER")))
            .Should().ThrowAsync<ArgumentException>();
        _ = harness.Workflow.DidNotReceive().ApproveWorkflowAsync(Arg.Any<Guid>(),
            Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OrdinaryRevision_CannotBorrowAnotherRevisionsSubjectApprovalLane()
    {
        var harness = new Harness(currentVersion: 3);
        var revision = await harness.SeedRevisionAsync(SecurityMasterRevisionStateDto.Draft, actor: "maker");
        var workflowId = Guid.NewGuid();
        var otherRevision = Guid.NewGuid();
        var authority = Substitute.For<ISecurityMasterRevisionWorkflowAuthority>();
        authority.ResolveAsync(otherRevision, "maker", Arg.Any<CancellationToken>())
            .Returns(new SecurityMasterRevisionWorkflowAuthority(workflowId, otherRevision,
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"), "maker", "retained-source", new string('a', 64)));
        var realGate = new OperationsContinuityWorkflowService(
            new InMemoryOperationsContinuityRepository(new OperationsStatusDerivationService()),
            new InMemoryOperationsWorkflowAuditStore(), new OperationsStatusDerivationService(),
            revisionWorkflowAuthority: authority);
        var started = await realGate.StartSecurityMasterRevisionWorkflowAsync(workflowId, otherRevision, "maker");
        started.Success.Should().BeTrue();
        harness.Workflow.GetAsync(workflowId, Arg.Any<CancellationToken>()).Returns(started.Workflow);
        harness.Workflow.StartDraftReviewAsync(workflowId, Arg.Any<long>(), revision, "maker", Arg.Any<CancellationToken>())
            .Returns(call => realGate.StartDraftReviewAsync(workflowId, call.Arg<long>(), revision, "maker"));

        await harness.Service.Invoking(service => service.SubmitForApprovalAsync(
            Submit(revision, workflowId, submitter: "maker", reviewer: "checker")))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*verified book*");
        _ = harness.Workflow.DidNotReceive().SubmitForApprovalAsync(Arg.Any<Guid>(),
            Arg.Any<OperationsSubmitApprovalRequestDto>(), Arg.Any<CancellationToken>());
    }
}
