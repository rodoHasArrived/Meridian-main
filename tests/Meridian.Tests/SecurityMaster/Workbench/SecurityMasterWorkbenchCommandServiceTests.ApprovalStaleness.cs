using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

/// <summary>
/// Approval-time stale-proposal refusal. Before this check, an approval bound to a superseded
/// canonical base succeeded and irreversibly approved the gate; staleness surfaced only at publish,
/// stranding the revision Approved but unpublishable. The reviewer must not approve a value judged
/// against a base they never saw.
/// </summary>
public sealed partial class SecurityMasterWorkbenchCommandServiceTests
{
    // The harness projection sits at canonical version 3 with this maturity.
    private static readonly object CurrentBondTerms = new { issueDate = "2026-01-01", maturity = "2031-06-15", par = 100m };

    [Fact]
    public async Task Approve_ProposalDraftedAgainstASupersededFieldValue_IsRefusedBeforeTheGate()
    {
        var workflowId = Guid.NewGuid();
        var harness = new Harness(currentVersion: 3);
        harness.SetProjectionAssetTerms("Bond", CurrentBondTerms);
        // Drafted at version 2, when maturity was still 2030-01-01; version 3 changed it.
        var baseSnapshot = Snapshot(new { issueDate = "2026-01-01", maturity = "2030-01-01", par = 100m });
        var revisionId = await SeedSubmittedFieldEditAsync(harness, workflowId, new SecurityMasterRevisionFieldBase(2, baseSnapshot));

        var approve = () => harness.Service.ApproveRevisionAsync(new ApproveSecurityMasterRevisionRequest(
            SecurityId, revisionId, workflowId, 4, "ops.actor", "ops.reviewer", "Approved.", "rp-1"));

        var refusal = (await approve.Should().ThrowAsync<StaleFieldProposalException>()).Which;
        refusal.BaseVersion.Should().Be(2);
        refusal.CurrentVersion.Should().Be(3);
        refusal.FieldPath.Should().Be("assetSpecificTerms.maturity");
        _ = harness.Workflow.DidNotReceive().ApproveWorkflowAsync(
            Arg.Any<Guid>(), Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>());
        (await harness.Revisions.GetAsync(revisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Submitted,
            "the irreversible gate decision was never taken, so the operator can discard and restage");
    }

    [Fact]
    public async Task Approve_VersionMovedButEditedFieldUnchanged_StillApproves()
    {
        // A later amendment to another field moves the version without touching the proposed field;
        // the publish-time merge accepts this, so approval must too.
        var workflowId = Guid.NewGuid();
        var harness = new Harness(currentVersion: 3);
        harness.SetProjectionAssetTerms("Bond", CurrentBondTerms);
        var revisionId = await SeedSubmittedFieldEditAsync(harness, workflowId, new SecurityMasterRevisionFieldBase(2, Snapshot(CurrentBondTerms)));
        harness.Workflow.ApproveWorkflowAsync(workflowId, Arg.Any<OperationsApprovalDecisionRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(SuccessTransition(newVersion: 5));

        await harness.Service.ApproveRevisionAsync(new ApproveSecurityMasterRevisionRequest(
            SecurityId, revisionId, workflowId, 4, "ops.actor", "ops.reviewer", "Approved.", "rp-1"));

        (await harness.Revisions.GetAsync(revisionId))!.State.Should().Be(SecurityMasterRevisionStateDto.Approved);
    }

    private static string Snapshot(object terms)
        => SecurityAssetTermsFieldSnapshot.Capture("Bond", JsonSerializer.SerializeToElement(terms), "assetSpecificTerms.maturity")!;

    private static async Task<Guid> SeedSubmittedFieldEditAsync(Harness harness, Guid workflowId, SecurityMasterRevisionFieldBase fieldBase)
    {
        var draft = await harness.Revisions.CreateDraftAsync(
            SecurityId, "ops.analyst", "assetSpecificTerms.maturity", DateTimeOffset.UtcNow, "Vendor corrected the maturity.",
            null, new SecurityMasterRevisionFieldValue("2032-01-01"), fieldBase);
        draft.FieldBaseRecorded.Should().BeTrue("the fixture must exercise the recorded-base path");
        await harness.Revisions.TransitionAsync(
            draft.RevisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted, "ops.analyst",
            workflowIdForSubmit: workflowId);
        return draft.RevisionId;
    }
}
