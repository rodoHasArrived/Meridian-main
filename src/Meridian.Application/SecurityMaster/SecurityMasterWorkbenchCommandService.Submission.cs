using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterWorkbenchCommandService
{
    public async Task<SecurityMasterEditResultDto> SubmitForApprovalAsync(
        SubmitSecurityMasterRevisionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The ENTIRE submission — preflight, gate-workflow mutation, and revision transition —
        // runs under the same per-security gate the field-edit, approval, and discard routes
        // hold. Without it, a discard can transition the revision to Rejected and withdraw its
        // overlay while this method awaits the external workflow submission: the submission then
        // commits a Submitted workflow before the Draft→Submitted CAS fails, leaving an unbound,
        // still-approvable workflow the discard never retired (it observed a plain Draft).
        var fieldEditGate = await AcquireFieldEditGateAsync(request.SecurityId, ct).ConfigureAwait(false);
        try
        {
            return await ExecuteMutationAsync(request.SecurityId,
                () => SubmitForApprovalUnderGateAsync(request, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            fieldEditGate.Dispose();
        }
    }

    private async Task<SecurityMasterEditResultDto> SubmitForApprovalUnderGateAsync(
        SubmitSecurityMasterRevisionRequest request, CancellationToken ct)
    {
        // Preflight the revision BEFORE mutating the approval gate: a stale/mistyped revision id must
        // not leave an orphaned submitted workflow that can never be published. The TransitionAsync
        // CAS below remains the authority against concurrent advancement.
        var revision = await EnsureRevisionInStateAsync(
            request.RevisionId, request.SecurityId, SecurityMasterRevisionStateDto.Draft, ct).ConfigureAwait(false);

        var currentVersion = await GetCurrentVersionAsync(request.SecurityId, ct).ConfigureAwait(false);
        if (revision.FieldPath is { } path && SecurityAssetTermsFieldEditValidator.TargetsAssetSpecificTerms(path))
        {
            // Recheck at submission: another staged edit or a canonical refresh may have changed
            // the anchors/scalars since the draft was created. A clear removes an overlay only.
            var staged = revision.FieldValueRecorded ? null : await TryGetStagedOverrideValuesAsync(request.SecurityId, ct).ConfigureAwait(false);
            var value = revision.FieldValueRecorded ? revision.FieldValue
                : staged is not null && staged.TryGetValue(path, out var currentValue) ? currentValue : null;
            await EnsureFieldEditIsSchemaValidAsync(new UpdateSecurityFieldRequest(request.SecurityId,
                currentVersion, path, value, revision.FieldEffectiveFrom ?? revision.CreatedAt,
                revision.Actor, revision.FieldJustification ?? "Revalidate staged asset terms before submission."), ct).ConfigureAwait(false);
        }
        if (revision.ImportMember is not null && request.Actor != revision.DraftedBy)
            throw new ArgumentException("Only the maker of the retained file can submit an import revision.");
        var rationale = string.IsNullOrWhiteSpace(request.Note)
            ? "Security Master revision submitted for approval."
            : request.Note!;

        if (request.WorkflowId is { } workflowId)
        {
            // A governed submission must name an INDEPENDENT reviewer. Defaulting a blank reviewer to
            // the submitter would create a self-approval path, because the approval gate only checks
            // the approving reviewer matches the assigned reviewer — it does not enforce independence.
            if (string.IsNullOrWhiteSpace(request.Reviewer))
            {
                throw new ArgumentException(
                    "An independent reviewer is required to submit a Security Master revision for approval.",
                    nameof(request));
            }
            ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
            if (string.Equals(request.Reviewer.Trim(), request.Actor.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "The reviewer must be independent from the submitter; self-approval is not permitted.",
                    nameof(request));
            }

            EnsureReviewerIsIndependentOfDrafter(request.Reviewer, revision);
            var expectedVersion = request.ExpectedWorkflowVersion;
            if (revision.ImportMember is null && revision.RepairBatchId is null)
            {
                if (_requireImpactPreview() && string.IsNullOrWhiteSpace(revision.FundProfileId)
                    && !SecurityMasterSecurityCreation.IsCreationRevision(revision))
                    throw new ArgumentException("Impact review requires a fund profile. Discard this unscoped draft and stage it in the affected fund.");
                // The selected close supplies accounting coordinates only. It must never receive
                // the submission, approval, rejection or report-pack evidence for a security edit.
                var binding = await _approvalWorkflow.StartDraftReviewAsync(workflowId, expectedVersion,
                    revision.RevisionId, request.Actor, ct).ConfigureAwait(false)
                    ?? throw new ArgumentException("Only the draft maker can submit. Select a close with a verified book, period and matching fund owner.");
                workflowId = binding.WorkflowId;
                expectedVersion = binding.Version;
            }
            else
                await EnsureRevisionWorkflowPurposeAsync(revision, workflowId, ct).ConfigureAwait(false);

            // The submission rationale carries a durable REVISION-IDENTITY marker into the
            // workflow's approval evidence. Reconciling a stranded half-submission (below) is only
            // safe for the exact interrupted submission: without the marker, ANY draft — even one
            // for another security — could claim an already-submitted workflow as its own
            // interrupted submission and bind to it, letting one gate approval decide multiple
            // unrelated edits through the approve-side reconciliation.
            var reference = $"security-master-revision:{request.RevisionId:D}";
            var revisionMarker = $"[{reference}]";
            var dto = new OperationsSubmitApprovalRequestDto(
                ExpectedVersion: expectedVersion,
                Actor: request.Actor,
                Reviewer: request.Reviewer!,
                Rationale: $"{rationale} {revisionMarker}",
                ReportPackId: reference);

            var result = await _approvalWorkflow.SubmitForApprovalAsync(workflowId, dto, ct).ConfigureAwait(false);
            var submittedVersion = result.NewVersion ?? currentVersion;
            if (!result.Success)
            {
                // RECONCILE a stranded half-submission instead of dead-ending. The gate submission
                // is irreversible: if a prior attempt submitted the workflow but failed (or was
                // canceled) before the revision transition below committed, the workflow is
                // Submitted/ReviewerAssigned while the revision is still an unbound Draft — and
                // the gate rejects every retry because the workflow is no longer draft-state, so
                // without this branch the revision could never bind or submit, while the orphaned
                // workflow stayed independently approvable. Only the EXACT interrupted submission
                // reconciles: the workflow's recorded submission evidence must name THIS revision
                // (the rationale marker persisted by the prior attempt); any other gate failure —
                // including a workflow submitted for a different revision — still rejects.
                var submittedWorkflow = await _approvalWorkflow.GetAsync(workflowId, ct).ConfigureAwait(false);
                var recordedSubmission = submittedWorkflow is
                { ApprovalState: OperationsApprovalStateDto.Submitted or OperationsApprovalStateDto.ReviewerAssigned }
                    ? submittedWorkflow.Approvals.LastOrDefault(static approval =>
                        approval.Status is OperationsApprovalStateDto.Submitted or OperationsApprovalStateDto.ReviewerAssigned)
                    : null;
                if (recordedSubmission?.Rationale?.Contains(revisionMarker, StringComparison.OrdinalIgnoreCase) != true
                    || !string.Equals(recordedSubmission.Operator?.Trim(), request.Actor.Trim(), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(recordedSubmission.Reviewer?.Trim(), request.Reviewer.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Submit for approval was blocked ({result.ErrorCode}): {result.ErrorMessage}");
                }

                submittedVersion = submittedWorkflow!.Version;
                _logger.LogWarning(
                    "Approval gate workflow {WorkflowId} is already submitted while revision {RevisionId} for {SecurityId} is still an unbound Draft; reconciling the stranded revision transition and binding.",
                    workflowId, request.RevisionId, request.SecurityId);
            }

            // Advance the durable revision lifecycle only after the gate accepts the submission, and
            // bind the submitting workflow so approval can be restricted to this same lane.
            await _revisions.TransitionAsync(
                request.RevisionId,
                SecurityMasterRevisionStateDto.Draft,
                SecurityMasterRevisionStateDto.Submitted,
                request.Actor,
                workflowIdForSubmit: workflowId,
                ct: ct).ConfigureAwait(false);

            _logger.LogInformation(
                "Security Master revision {RevisionId} for {SecurityId} submitted through approval gate workflow {WorkflowId}",
                request.RevisionId, request.SecurityId, workflowId);

            return BuildLifecycleResult(request.SecurityId, request.RevisionId, submittedVersion,
                SecurityMasterRevisionStateDto.Submitted, request.Actor, rationale, "operator-field-edit-submitted",
                "Revision submitted for independent review.") with
            { WorkflowId = workflowId };
        }

        // A workflow-less submission is rejected at the service boundary, matching the governed
        // HTTP endpoint: the only approval command routes through the operations-continuity gate
        // and requires the revision's BOUND workflow to match the approving one, so a revision
        // submitted with no workflow binding could never be approved — it would strand permanently
        // in Submitted with no transition back to Draft and no alternate approval path.
        throw new ArgumentException(
            "A Security Master revision submission requires an approval workflow. Supply the WorkflowId of the " +
            "operations-continuity workflow governing this revision; a workflow-less submission cannot be " +
            "approved and would strand the revision in Submitted.",
            nameof(request));
    }
}
