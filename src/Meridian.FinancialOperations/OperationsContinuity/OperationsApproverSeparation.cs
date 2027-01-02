using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.OperationsContinuity;

/// <summary>
/// The caller-dependent part of <see cref="OperationsContinuityWorkflow.GetApproveTransitionBlocker"/>:
/// the submitting operator cannot decide their own approval, and an assigned reviewer is the only
/// one who can. Evaluated for the reader so the browser states it before the operator acts; the
/// approve endpoint still runs the full rule.
/// </summary>
public static class OperationsApproverSeparation
{
    public const string SelfDecisionRefusal =
        "The operator who submitted this approval cannot decide it; a different reviewer is required.";

    /// <summary>The caller's result, or null when the workflow has no pending approval.</summary>
    /// <param name="singlePerson">The workflow's book lets one person approve their own work, with a label.</param>
    public static OperationsApproverSeparationDto? For(
        OperationsContinuityWorkflowDto workflow, string caller, bool singlePerson = false)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        if (workflow.ApprovalState is not OperationsApprovalStateDto.Submitted and not OperationsApprovalStateDto.ReviewerAssigned)
        {
            return null;
        }

        var reviewer = caller.Trim();
        var submission = workflow.Approvals.LastOrDefault(static approval =>
            approval.Status is OperationsApprovalStateDto.Submitted or OperationsApprovalStateDto.ReviewerAssigned);
        var ownSubmission = SelfAttestedStep.SamePerson(submission?.Operator, reviewer);
        if (ownSubmission && !(singlePerson && workflow.Purpose == OperationsWorkflowPurposeDto.Close))
        {
            return new OperationsApproverSeparationDto(false, SelfDecisionRefusal, reviewer);
        }

        if (submission?.Reviewer is { } assigned && !string.IsNullOrWhiteSpace(assigned) &&
            !string.Equals(assigned.Trim(), reviewer, StringComparison.OrdinalIgnoreCase))
        {
            return new OperationsApproverSeparationDto(false,
                $"This approval is assigned to reviewer '{assigned.Trim()}'; only that reviewer can decide it.", reviewer);
        }

        return new OperationsApproverSeparationDto(true, null, reviewer) { SelfAttested = ownSubmission };
    }
}
