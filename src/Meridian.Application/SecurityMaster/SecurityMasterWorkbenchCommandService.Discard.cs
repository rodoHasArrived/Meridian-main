using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Discard seam of the workbench command service: the TERMINAL path for staged revisions,
/// including bound-workflow retirement, overlay-ownership resolution, superseded-sibling
/// terminalization, and the compensating re-discard reconciliation for incomplete withdrawals.
/// </summary>
public sealed partial class SecurityMasterWorkbenchCommandService
{
    private async Task VerifyBlockedIdentifierWithdrawalAsync(SecurityMasterRevisionRecord revision,
        DiscardSecurityMasterRevisionRequest request, CancellationToken ct)
    {
        var change = SecurityMasterIdentifierChange.IsChangeRevision(revision)
            ? SecurityMasterIdentifierChange.Parse(revision.RevisionId, revision.FieldValue) : null;
        var proposer = change?.ProposedBy ?? SecurityLifecycleProposal.Read(revision).Actor;
        // Earlier hosts recorded a reconciliation caller in Actor after interrupted approval.
        // Only the bound workflow identifies the reviewer who actually approved the change.
        var workflow = revision.WorkflowId is Guid workflowId
            ? await _approvalWorkflow.GetAsync(workflowId, ct).ConfigureAwait(false) : null;
        var reviewer = workflow?.ApprovalState == OperationsApprovalStateDto.Approved
            ? workflow.Approvals.LastOrDefault(approval => approval.Status == OperationsApprovalStateDto.Approved)?.Reviewer
            : null;
        if (string.IsNullOrWhiteSpace(request.Reason) || string.IsNullOrWhiteSpace(request.Actor)
            || !string.Equals(request.Actor.Trim(), reviewer?.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Actor.Trim(), proposer.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Actor.Trim(), revision.DraftedBy?.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Actor.Trim(), revision.SubmittedBy?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new SecurityMasterRevisionStateException(revision.RevisionId,
                "only the independent approving reviewer may withdraw a blocked identifier change or restore, with a reason.");

        // A Submitted revision cannot publish. If a concurrent retry promotes it, the withdrawal's
        // compare-and-set on Submitted fails. An Approved revision can publish and must be locked.
        if (revision.State == SecurityMasterRevisionStateDto.Approved && _revisions is PostgresSecurityMasterRevisionStore durable)
            await durable.LockApprovedRevisionAsync(request.SecurityId, request.RevisionId, ct).ConfigureAwait(false);
        var history = await _eventStore.LoadAsync(request.SecurityId, ct).ConfigureAwait(false);
        var store = _projectionStore ?? throw new InvalidOperationException("Security Master unavailable.");
        var current = await store.GetProjectionAsync(request.SecurityId, ct).ConfigureAwait(false);
        if (current is null || history.Any(e => SecurityMasterWriteAuthority.BelongsToRevision(e, request.RevisionId)))
            throw new SecurityMasterRevisionStateException(revision.RevisionId,
                "withdrawal requires an unapplied change. Retry publication for an applied change.");
        if (change is null)
        {
            if (current.Status != SecurityStatusDto.Inactive
                || !await SecurityLifecycleProposal.HasRestoreConflictAsync(store, current, DateTimeOffset.UtcNow, ct).ConfigureAwait(false))
                throw new SecurityMasterRevisionStateException(revision.RevisionId,
                    "withdrawal requires an unapplied restore blocked by an overlapping identifier or alias.");
            return;
        }
        if (SecurityMasterIdentifierChange.FindClosedAt(current.Identifiers, change.Kind, change.OldValue,
                change.Provider, change.EffectiveAt) is not null
            || (current.Status == SecurityStatusDto.Active
                && !await SecurityMasterIdentifierChange.HasOtherClaimAsync(store, request.SecurityId, change.Kind,
                    change.NewValue, change.Provider, change.EffectiveAt, ct).ConfigureAwait(false)))
            throw new SecurityMasterRevisionStateException(revision.RevisionId,
                "withdrawal requires an unapplied replacement blocked by retirement or another owner. Retry publication for an applied change.");
    }

    private async Task EnsureDraftCanBeDiscardedAsync(SecurityMasterRevisionRecord revision, CancellationToken ct)
    {
        // Check under the same mutation gate as submission, including when retiring a sibling.
        // The external submission can survive a rollback of the revision binding. Do not
        // leave a separate workflow approvable after its unbound draft has been discarded.
        if (revision is { State: SecurityMasterRevisionStateDto.Draft, WorkflowId: null, RepairBatchId: null, ImportMember: null }
            && await _approvalWorkflow.GetAsync(revision.RevisionId, ct).ConfigureAwait(false) is
            {
                Purpose: OperationsWorkflowPurposeDto.SecurityMasterRevision,
                ApprovalState: OperationsApprovalStateDto.Submitted or OperationsApprovalStateDto.ReviewerAssigned or OperationsApprovalStateDto.Approved
            })
            throw new SecurityMasterRevisionStateException(revision.RevisionId,
                "the approval submission was interrupted. Retry submission with the original accounting workflow and reviewer before discarding.");
    }

    public async Task<SecurityMasterEditResultDto> DiscardRevisionAsync(
        DiscardSecurityMasterRevisionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Discard is the TERMINAL path for a staged revision an operator abandons (Draft) or the
        // bound workflow rejects (Submitted). Without it, any staged sibling defers the
        // security-level override decision forever — the overlay stays Pending and no later
        // approved revision can ever converge it, blocking governed runs indefinitely.
        var revision = await GetVisibleRevisionAsync(request.RevisionId, ct).ConfigureAwait(false);
        if (revision is null)
        {
            throw new SecurityMasterRevisionStateException(request.RevisionId, "no such revision.");
        }
        if (revision.SecurityId != request.SecurityId)
        {
            throw new SecurityMasterRevisionStateException(
                request.RevisionId, $"belongs to security '{revision.SecurityId:D}', not '{request.SecurityId:D}'.");
        }
        // A Rejected revision may be RE-discarded: if a prior discard's transition committed but
        // its withdrawal failed or was canceled, the retry skips the transition and reconciles
        // the withdrawal instead of stranding a Pending overlay value behind an unretryable
        // state precondition.
        var withdrawBlockedChange = revision.State == SecurityMasterRevisionStateDto.Approved
            && SecurityLifecycleProposal.IsWithdrawalCandidate(revision);
        if (!withdrawBlockedChange && revision.State is not (SecurityMasterRevisionStateDto.Draft
            or SecurityMasterRevisionStateDto.Submitted
            or SecurityMasterRevisionStateDto.Approved
            or SecurityMasterRevisionStateDto.Rejected))
        {
            throw new SecurityMasterRevisionStateException(
                request.RevisionId,
                $"only Draft or Submitted revisions can be discarded (or Rejected ones re-discarded to reconcile " +
                $"an incomplete withdrawal); the revision is {revision.State}.");
        }

        // Retire the BOUND approval workflow before the revision transition: a discarded
        // submission must not leave its workflow approvable, or the generic operations-continuity
        // approval endpoint (which does not consult the revision) could later record approval
        // evidence for an abandoned change. Fail closed — a workflow that cannot be retired keeps
        // the revision Submitted. A durable approval cannot be reversed. Only a proven stale,
        // unpublished field edit can be abandoned after the decision.
        var approved = revision.State == SecurityMasterRevisionStateDto.Approved;
        if (revision.State == SecurityMasterRevisionStateDto.Submitted && revision.WorkflowId is Guid boundWorkflowId)
        {
            var boundWorkflow = await _approvalWorkflow.GetAsync(boundWorkflowId, ct).ConfigureAwait(false);
            approved = boundWorkflow?.ApprovalState == OperationsApprovalStateDto.Approved;
            if (approved && SecurityLifecycleProposal.IsWithdrawalCandidate(revision))
                withdrawBlockedChange = true;

            if (boundWorkflow is { ApprovalState: OperationsApprovalStateDto.Submitted or OperationsApprovalStateDto.ReviewerAssigned })
            {
                // Reviewer evidence must name the person who actually decided: when the workflow
                // has an ASSIGNED reviewer, only that reviewer may discard the submission — the
                // rejection record would otherwise attribute the decision to a reviewer who never
                // made it. An unassigned workflow records the discarding actor.
                var assignedReviewer = boundWorkflow.Approvals
                    .Select(static approval => approval.Reviewer)
                    .LastOrDefault(static reviewer => !string.IsNullOrWhiteSpace(reviewer));
                if (assignedReviewer is not null
                    && !string.Equals(assignedReviewer.Trim(), request.Actor?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new SecurityMasterRevisionStateException(
                        request.RevisionId,
                        $"its bound approval workflow is assigned to reviewer '{assignedReviewer}'; only the assigned " +
                        "reviewer may discard a submitted revision, so the rejection evidence names the person who " +
                        "actually decided.");
                }

                var rejectResult = await _approvalWorkflow.RejectWorkflowAsync(
                    boundWorkflowId,
                    new OperationsRejectWorkflowRequestDto(
                        ExpectedVersion: boundWorkflow.Version,
                        Actor: request.Actor,
                        Reviewer: request.Actor,
                        Rationale: string.IsNullOrWhiteSpace(request.Reason)
                            ? "Security Master revision discarded."
                            : request.Reason!,
                        ReasonCode: "SecurityMasterRevisionDiscarded"),
                    ct).ConfigureAwait(false);
                if (!rejectResult.Success)
                {
                    throw new InvalidOperationException(
                        $"The bound approval workflow for revision '{request.RevisionId:D}' could not be retired " +
                        $"({rejectResult.ErrorCode}): {rejectResult.ErrorMessage}. The revision remains Submitted.");
                }
            }
            // A missing or already-Rejected workflow needs no retirement.
        }

        // The transition and the override withdrawal run under the same per-security gate the
        // field-edit and approval routes use, so a discard cannot interleave with an in-flight
        // edit's patch→draft window or an approval's staged-revision check.
        var fieldEditGate = await AcquireFieldEditGateAsync(request.SecurityId, ct).ConfigureAwait(false);
        try
        {
            await ExecuteMutationAsync(request.SecurityId, async () =>
            {
                // A historical identifier window proposal stages no overlay value, so its discard is
                // the transition alone: there is no key to withdraw, restore, or re-attribute.
                await EnsureDraftCanBeDiscardedAsync(revision, ct).ConfigureAwait(false);
                var governsOverlayValue = !string.IsNullOrWhiteSpace(revision.FieldPath)
                    && !SecurityMasterHistoricalIdentifierWindow.IsWindowRevision(revision)
                    && !SecurityLifecycleProposal.IsPath(revision.FieldPath)
                    && !SecurityMasterIdentifierChange.IsChangeRevision(revision)
                    && !SecurityMasterSecurityCreation.IsCreationRevision(revision);

                if (approved && !withdrawBlockedChange)
                {
                    if (!governsOverlayValue || revision.WorkflowId is not Guid workflowId
                        || await _approvalWorkflow.GetAsync(workflowId, ct).ConfigureAwait(false) is not
                        { ApprovalState: OperationsApprovalStateDto.Approved } workflow
                        || !workflow.Approvals.Any(a => a.Status == OperationsApprovalStateDto.Approved
                            && !string.IsNullOrWhiteSpace(a.Reviewer)))
                        throw new SecurityMasterRevisionStateException(request.RevisionId,
                            "an already Approved revision needs a bound, reviewed field edit for stale withdrawal.");

                    await EnsureRevisionWorkflowPurposeAsync(revision, workflowId, ct).ConfigureAwait(false);
                    try
                    {
                        await EnsureRevisionBaseIsCurrentAsync(revision, ct).ConfigureAwait(false);
                        throw new SecurityMasterRevisionStateException(request.RevisionId,
                            "its bound approval workflow is already Approved; retry approval or publication.");
                    }
                    catch (StaleFieldProposalException)
                    {
                        // A prior successful canonical merge also moves the field. Preserve its
                        // recovery path even when publication stopped before routing completed.
                        var history = await _eventStore.LoadAsync(request.SecurityId, ct).ConfigureAwait(false);
                        if (history.Any(e => SecurityMasterWriteAuthority.BelongsToRevision(e, revision.RevisionId)))
                            throw new SecurityMasterRevisionStateException(request.RevisionId,
                                "the canonical amendment has committed; resume publication.");
                    }
                }

                // Overlay ownership resolves BEFORE any transition so sibling preconditions can fail
                // the discard closed while the revision is still untouched. Ownership follows staging
                // ORDER: the overlay key holds the value of the LATEST-staged live revision for the
                // path. A LATER sibling that is Draft, Submitted, OR Approved means the discarded
                // revision's value was already replaced — the key carries the sibling's value and
                // stays. Otherwise the discarded revision owns the key; OLDER same-path siblings had
                // their values superseded at staging time. When the latest remaining sibling durably RECORDED its
                // staged value, the discard restores that exact value to the overlay so the sibling
                // keeps governing what its reviewer sees. Only legacy siblings without recorded
                // values are unrecoverable — they cannot be left approvable (a sibling that later
                // reached Approved would publish through a NotPending override decision with its
                // approved value present nowhere): older DRAFT siblings are terminalized to Rejected
                // alongside the withdrawal, and an older SUBMITTED or APPROVED sibling refuses the
                // discard outright — its value is under active review (or already decided) and
                // silently invalidating it is not this actor's call.
                var laterSiblingOwnsPath = false;
                SecurityMasterRevisionRecord? restoreOwner = null;
                SecurityMasterRevisionRecord[] supersededDraftSiblings = [];
                if (governsOverlayValue)
                {
                    var revisions = await _revisions.ListBySecurityAsync(request.SecurityId, ct).ConfigureAwait(false);
                    var samePathSiblings = revisions
                        .Where(other => other.RevisionId != request.RevisionId
                            && string.Equals(other.FieldPath, revision.FieldPath, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    // PUBLISHED siblings are owners too: a re-discard retried after a later sibling
                    // published (the original response was lost) must find that sibling owning the
                    // key and leave it in place — withdrawing would silently erase the value the
                    // sibling already published.
                    laterSiblingOwnsPath = samePathSiblings.Any(other =>
                        other.State is SecurityMasterRevisionStateDto.Draft
                            or SecurityMasterRevisionStateDto.Submitted
                            or SecurityMasterRevisionStateDto.Approved
                            or SecurityMasterRevisionStateDto.Published
                        && other.CreatedAt > revision.CreatedAt);
                    if (!laterSiblingOwnsPath)
                    {
                        // The LATEST remaining live sibling becomes the key's owner. When its exact
                        // staged value was durably recorded on the revision, the discard RESTORES that
                        // value instead of withdrawing the key — the sibling keeps governing precisely
                        // what its reviewer sees (an approved predecessor publishes its reviewed
                        // value; a draft/submitted one continues review over its own; a published one
                        // gets its already-decided value and decision back). Only legacy siblings
                        // predating value persistence fall back to the fail-closed handling below,
                        // because their values are genuinely unrecoverable.
                        var liveSiblings = samePathSiblings
                            .Where(static other => other.State is SecurityMasterRevisionStateDto.Draft
                                or SecurityMasterRevisionStateDto.Submitted
                                or SecurityMasterRevisionStateDto.Approved
                                or SecurityMasterRevisionStateDto.Published)
                            .ToArray();
                        var latestLive = liveSiblings
                            .OrderByDescending(static other => other.CreatedAt)
                            .FirstOrDefault();
                        if (latestLive is { FieldValueRecorded: true })
                        {
                            restoreOwner = latestLive;
                        }
                        else
                        {
                            var blockingSiblings = liveSiblings
                                .Where(static other => other.State is SecurityMasterRevisionStateDto.Submitted
                                    or SecurityMasterRevisionStateDto.Approved
                                    or SecurityMasterRevisionStateDto.Published)
                                .Select(static other => other.RevisionId)
                                .ToArray();
                            if (blockingSiblings.Length > 0)
                            {
                                throw new SecurityMasterRevisionStateException(
                                    request.RevisionId,
                                    $"withdrawing its staged override value at '{revision.FieldPath}' would invalidate older " +
                                    $"revision(s) {string.Join(", ", blockingSiblings.Select(static id => $"'{id:D}'"))} that are " +
                                    "already Submitted, Approved, or Published for the same field with values superseded at " +
                                    "staging time. Decide or discard those revisions first.");
                            }

                            supersededDraftSiblings = liveSiblings
                                .Where(static other => other.State == SecurityMasterRevisionStateDto.Draft)
                                .ToArray();
                        }
                    }
                }

                foreach (var sibling in supersededDraftSiblings)
                    await EnsureDraftCanBeDiscardedAsync(sibling, ct).ConfigureAwait(false);

                if (withdrawBlockedChange)
                {
                    await VerifyBlockedIdentifierWithdrawalAsync(revision, request, ct).ConfigureAwait(false);
                    await _revisions.WithdrawBlockedIdentifierAsync(request.RevisionId, request.Actor, request.Reason!, revision.State, ct)
                        .ConfigureAwait(false);
                }
                else if (revision.State is SecurityMasterRevisionStateDto.Draft or SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved)
                {
                    await _revisions.TransitionAsync(
                        request.RevisionId,
                        revision.State,
                        SecurityMasterRevisionStateDto.Rejected,
                        request.Actor,
                        ct: ct).ConfigureAwait(false);
                }

                // Withdraw the revision's staged override value. Once the transition has committed,
                // the withdrawal runs on CancellationToken.None — a canceled request must not strand
                // a Rejected revision with its Pending value still in the overlay (and if anything
                // here still fails, re-discarding the Rejected revision reconciles it).
                if (governsOverlayValue)
                {
                    // Ownership is verified against the overlay's CURRENT value, not only revision
                    // siblings: a generic-route patch can replace the key after this revision staged
                    // it (e.g. while it sat Rejected awaiting a re-discard, when nothing blocks
                    // patches), and withdrawing or restoring over that replacement would silently
                    // delete a value this revision never staged. Only a PRESENT key carrying a
                    // DIFFERENT value blocks — an absent key is the normal completed-withdrawal /
                    // sparse-overlay state, and legacy revisions without recorded values have nothing
                    // to verify against.
                    var revisionOwnsCurrentValue = true;
                    if (!laterSiblingOwnsPath && revision.FieldValueRecorded)
                    {
                        var currentOverlay = await _overrides.GetAsync(request.SecurityId, CancellationToken.None).ConfigureAwait(false);
                        string? currentValue = null;
                        var keyPresent = false;
                        if (currentOverlay is not null)
                        {
                            foreach (var (path, value) in currentOverlay.Values)
                            {
                                if (string.Equals(path, revision.FieldPath, StringComparison.OrdinalIgnoreCase))
                                {
                                    currentValue = value;
                                    keyPresent = true;
                                    break;
                                }
                            }
                        }

                        revisionOwnsCurrentValue = !keyPresent
                            || (revision.FieldValue is not null
                                && string.Equals(currentValue, revision.FieldValue, StringComparison.Ordinal));
                    }

                    if (!revisionOwnsCurrentValue)
                    {
                        _logger.LogWarning(
                            "Discarded revision {RevisionId} for {SecurityId} left the override at {FieldPath} untouched: the overlay's current value is not the value this revision staged (a later generic-route patch replaced it), so the discard must not withdraw or restore over it.",
                            request.RevisionId, request.SecurityId, SanitizeForLog(revision.FieldPath));
                    }
                    else if (laterSiblingOwnsPath)
                    {
                        _logger.LogInformation(
                            "Discarded revision {RevisionId} for {SecurityId} left the staged override at {FieldPath} in place: a later staged revision owns the current value.",
                            request.RevisionId, request.SecurityId, SanitizeForLog(revision.FieldPath));
                    }
                    else if (restoreOwner is not null)
                    {
                        // RESTORE the exact value the latest remaining sibling governs (its recorded
                        // clear removes the key). The patch resets the overlay to Pending, which is
                        // the correct approval posture for every owner state: a draft/submitted owner
                        // was Pending anyway, and an approved owner's decision re-records at publish
                        // over precisely the value its reviewer approved.
                        var restoration = new OperatorOverridesPatchRequest(
                            SetValues: restoreOwner.FieldValue is null
                                ? null
                                : new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    [revision.FieldPath!] = restoreOwner.FieldValue,
                                },
                            RemoveKeys: restoreOwner.FieldValue is null ? [revision.FieldPath!] : null)
                        {
                            ReasonCode = string.IsNullOrWhiteSpace(request.Reason)
                                ? "staged revision discarded; predecessor revision's staged value restored"
                                : request.Reason,
                        };
                        var restored = await _overrides
                            .PatchAsync(request.SecurityId, restoration, request.Actor, CancellationToken.None)
                            .ConfigureAwait(false);

                        _logger.LogInformation(
                            "Discarded revision {RevisionId} for {SecurityId} restored the staged override at {FieldPath} to the value governed by revision {OwnerRevisionId}.",
                            request.RevisionId, request.SecurityId, SanitizeForLog(revision.FieldPath), restoreOwner.RevisionId);

                        // A PUBLISHED restore owner already carried its decision through the governed
                        // lifecycle — its restored value must not sit Pending behind
                        // SM_OVERRIDE_APPROVAL_REQUIRED with no revision left to approve it. The
                        // decision re-converges through the same deferral-aware seam publish uses
                        // (other staged revisions still defer it), naming the workflow's recorded
                        // reviewer; a draft/submitted/approved owner correctly stays Pending until its
                        // own approval or publish converges.
                        if (restoreOwner.State == SecurityMasterRevisionStateDto.Published)
                        {
                            await ExecuteBestEffortMutationStepAsync(request.SecurityId, async () =>
                            {
                                var decisionReviewer = request.Actor;
                                if (restoreOwner.WorkflowId is Guid ownerWorkflowId)
                                {
                                    var ownerWorkflow = await _approvalWorkflow
                                        .GetAsync(ownerWorkflowId, CancellationToken.None).ConfigureAwait(false);
                                    var workflowReviewer = ownerWorkflow?.Approvals
                                        .Select(static approval => approval.Reviewer)
                                        .LastOrDefault(static reviewer => !string.IsNullOrWhiteSpace(reviewer));
                                    if (!string.IsNullOrWhiteSpace(workflowReviewer))
                                    {
                                        decisionReviewer = workflowReviewer!;
                                    }
                                }

                                // The discard already holds this security's field-edit gate, and the
                                // gate is non-reentrant — the gated wrapper would deadlock here, so
                                // the decision goes through its under-gate core directly.
                                await RecordOverrideApprovalDecisionUnderGateAsync(
                                    request.SecurityId,
                                    restoreOwner.RevisionId,
                                    decisionReviewer,
                                    rationale: "Published revision's decision restored after a discard re-staged its value.",
                                    CancellationToken.None).ConfigureAwait(false);
                            }, ex => _logger.LogWarning(
                                    ex,
                                    "Re-recording the published revision {OwnerRevisionId}'s override decision for {SecurityId} failed after discarding revision {RevisionId}; the overlay stays Pending until reconciled.",
                                    restoreOwner.RevisionId, request.SecurityId, request.RevisionId)).ConfigureAwait(false);
                        }

                        // Lineage follows the restored value best-effort: the operator attribution row
                        // re-points to the owning revision (or is removed when the owner staged a clear).
                        if (_fieldProvenance is not null)
                        {
                            await ExecuteBestEffortMutationStepAsync(request.SecurityId, async () =>
                            {
                                if (restoreOwner.FieldValue is null)
                                {
                                    await _fieldProvenance.RemoveAsync(
                                        request.SecurityId,
                                        revision.FieldPath!,
                                        SecurityFieldProvenanceOrigins.OperatorFieldEdit,
                                        clearedAt: restored.UpdatedAt,
                                        ct: CancellationToken.None).ConfigureAwait(false);
                                }
                                else
                                {
                                    await _fieldProvenance.UpsertAsync(
                                        new SecurityFieldProvenanceRecord(
                                            request.SecurityId,
                                            revision.FieldPath!,
                                            OperatorSourceSystem,
                                            AsOf: restoreOwner.FieldEffectiveFrom,
                                            UpdatedBy: restoreOwner.Actor,
                                            Confidence: null,
                                            Origin: SecurityFieldProvenanceOrigins.OperatorFieldEdit,
                                            OriginReference: restoreOwner.RevisionId.ToString("D"),
                                            RecordedAt: restored.UpdatedAt),
                                        CancellationToken.None).ConfigureAwait(false);
                                }
                            }, ex => _logger.LogWarning(
                                    ex,
                                    "Re-pointing operator field-edit lineage for {SecurityId} field {FieldPath} to revision {OwnerRevisionId} failed after discarding revision {RevisionId}.",
                                    request.SecurityId, SanitizeForLog(revision.FieldPath), restoreOwner.RevisionId, request.RevisionId)).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        // Terminalize the superseded DRAFT siblings before the withdrawal: their
                        // unrecoverable values must not stay approvable once the key is gone. The CAS
                        // (expected Draft) fails closed against a concurrent submission — the failure
                        // propagates, the overlay stays intact, and re-discarding this Rejected
                        // revision reconciles the withdrawal after the sibling is decided.
                        foreach (var sibling in supersededDraftSiblings)
                        {
                            await _revisions.TransitionAsync(
                                sibling.RevisionId,
                                SecurityMasterRevisionStateDto.Draft,
                                SecurityMasterRevisionStateDto.Rejected,
                                request.Actor,
                                ct: CancellationToken.None).ConfigureAwait(false);
                        }

                        // The prior APPROVAL state is part of what the withdrawal must preserve for the
                        // SURVIVING overlay, mirroring the draft-creation compensation path: PatchAsync
                        // resets any nonempty overlay to Pending, so re-discarding a stale key out of
                        // an overlay whose remaining values were already decided (e.g. a later
                        // different-path revision approved and published while this revision sat
                        // Rejected with its withdrawal incomplete) would re-gate those published
                        // values behind SM_OVERRIDE_APPROVAL_REQUIRED with no revision left to
                        // re-approve them.
                        var priorOverlay = await _overrides.GetAsync(request.SecurityId, CancellationToken.None).ConfigureAwait(false);
                        var priorApprovalStatus = priorOverlay?.ApprovalStatus ?? SecurityOverrideApprovalStatusDto.NotRequested;
                        var priorReviewer = priorOverlay?.ReviewedBy;

                        var withdrawal = new OperatorOverridesPatchRequest(
                            SetValues: null,
                            RemoveKeys: [revision.FieldPath!])
                        {
                            ReasonCode = string.IsNullOrWhiteSpace(request.Reason)
                                ? "staged revision discarded; override withdrawn"
                                : request.Reason,
                        };
                        var withdrawn = await _overrides
                            .PatchAsync(request.SecurityId, withdrawal, request.Actor, CancellationToken.None)
                            .ConfigureAwait(false);

                        if (withdrawn.Values.Count > 0
                            && priorApprovalStatus is SecurityOverrideApprovalStatusDto.Approved or SecurityOverrideApprovalStatusDto.Rejected
                            && !string.IsNullOrWhiteSpace(priorReviewer))
                        {
                            await ExecuteBestEffortMutationStepAsync(request.SecurityId, async () =>
                            {
                                await _overrides.RecordApprovalDecisionAsync(
                                    request.SecurityId,
                                    new OperatorOverrideDecision(
                                        priorApprovalStatus,
                                        priorReviewer!,
                                        "Prior decision restored after a discard withdrew a stale override key.")
                                    { RestoresPriorDecision = true },
                                    CancellationToken.None).ConfigureAwait(false);
                            }, ex => _logger.LogWarning(
                                    ex,
                                    "Restoring the prior override decision for {SecurityId} failed after discarding revision {RevisionId}; the surviving overlay stays Pending until reconciled.",
                                    request.SecurityId, request.RevisionId)).ConfigureAwait(false);
                        }

                        if (supersededDraftSiblings.Length > 0)
                        {
                            _logger.LogWarning(
                                "Discarding revision {RevisionId} for {SecurityId} withdrew the overlay value at {FieldPath}; superseded draft revisions ({SupersededRevisionIds}) were rejected because their staged values are unrecoverable and must be re-staged.",
                                request.RevisionId, request.SecurityId, SanitizeForLog(revision.FieldPath),
                                string.Join(",", supersededDraftSiblings.Select(static other => other.RevisionId.ToString("D"))));
                        }

                        // Lineage follows the withdrawn value best-effort, mirroring a CLEAR: the
                        // operator attribution row must not keep reporting an asserted value the
                        // discard removed.
                        if (_fieldProvenance is not null)
                        {
                            await ExecuteBestEffortMutationStepAsync(request.SecurityId, async () =>
                            {
                                await _fieldProvenance.RemoveAsync(
                                    request.SecurityId,
                                    revision.FieldPath!,
                                    SecurityFieldProvenanceOrigins.OperatorFieldEdit,
                                    clearedAt: withdrawn.UpdatedAt,
                                    ct: CancellationToken.None).ConfigureAwait(false);
                            }, ex => _logger.LogWarning(
                                    ex,
                                    "Removing operator field-edit lineage for {SecurityId} field {FieldPath} failed after discarding revision {RevisionId}.",
                                    request.SecurityId, SanitizeForLog(revision.FieldPath), request.RevisionId)).ConfigureAwait(false);
                        }
                    }
                }

                // This discard may have removed the LAST staged revision that was deferring the
                // security-level decision for values whose governing revisions are all PUBLISHED
                // (e.g. a published owner's restored value stayed Pending because an unrelated draft
                // deferred it, and that draft is what was just discarded). No approval or publish
                // operation remains to converge such an overlay — every live revision is gone — so
                // the discard converges it here, best-effort.
                await TryConvergePublishedOverlayDecisionAsync(request).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            fieldEditGate.Dispose();
        }

        // The transition and withdrawal are durable by now — the discard has succeeded. The final
        // version read runs detached, matching the approve seam: a canceled request token must not
        // surface the completed discard as canceled and prompt a needless reconciliation retry.
        var currentVersion = await GetCurrentVersionAsync(request.SecurityId, CancellationToken.None).ConfigureAwait(false);

        _logger.LogInformation(
            "Security Master revision {RevisionId} for {SecurityId} discarded (Rejected) by {Actor}",
            request.RevisionId, request.SecurityId, SanitizeForLog(request.Actor));

        return BuildLifecycleResult(request.SecurityId, request.RevisionId, currentVersion,
            SecurityMasterRevisionStateDto.Rejected, request.Actor, request.Reason, "operator-field-edit-discarded",
            withdrawBlockedChange ? "The blocked identity proposal was withdrawn before publication."
                : "Staged revision discarded; the staged override value was withdrawn.");
    }

    /// <summary>
    /// Converges a Pending overlay whose surviving values are governed ONLY by Published revisions
    /// — the state left when discards remove every staged revision that was deferring a published
    /// owner's restored decision. No approval or publish operation remains that could record the
    /// decision (published revisions never re-enter the lifecycle), so the discard that removed
    /// the last deferring revision records Approved with the reviewer retained by the latest
    /// published revision's bound workflow. Best-effort: a failure leaves the overlay Pending and
    /// is logged; any live (Draft/Submitted/Approved) revision, or the absence of published
    /// evidence, leaves the decision to the normal approval/publish seams.
    /// </summary>
    private Task TryConvergePublishedOverlayDecisionAsync(DiscardSecurityMasterRevisionRequest request)
        => ExecuteBestEffortMutationStepAsync(request.SecurityId, async () =>
        {
            var overlay = await _overrides.GetAsync(request.SecurityId, CancellationToken.None).ConfigureAwait(false);
            if (overlay is not { Values.Count: > 0 }
                || overlay.ApprovalStatus != SecurityOverrideApprovalStatusDto.Pending)
            {
                return;
            }

            var revisions = await _revisions.ListBySecurityAsync(request.SecurityId, CancellationToken.None).ConfigureAwait(false);
            if (revisions.Any(static other => other.State is SecurityMasterRevisionStateDto.Draft
                or SecurityMasterRevisionStateDto.Submitted
                or SecurityMasterRevisionStateDto.Approved))
            {
                // A live revision still governs (or defers) the security-level decision.
                return;
            }

            var latestPublished = revisions
                .Where(static other => other.State == SecurityMasterRevisionStateDto.Published)
                .OrderByDescending(static other => other.CreatedAt)
                .FirstOrDefault();
            if (latestPublished is null)
            {
                // No published evidence to converge from; the Pending values await a new edit.
                return;
            }

            // The same per-key governance rule the decision seam enforces applies here: converging
            // records Approved for the ENTIRE surviving Values dictionary, and a key patched in
            // through the generic overrides route has no revision evidence — no published
            // reviewer ever saw its value. Only a WHOLE-RECORD published owner (the legacy
            // pre-field-edit posture, whose reviewer reviewed the record and overlay as one unit)
            // waives the scan; otherwise every surviving key's CURRENT VALUE needs revision
            // evidence, and an ungoverned key leaves the overlay Pending until it is withdrawn or
            // re-staged.
            if (!string.IsNullOrWhiteSpace(latestPublished.FieldPath))
            {
                var ungovernedKeys = overlay.Values
                    .Where(entry => !OverlayKeyHasRevisionEvidence(revisions, entry.Key, entry.Value))
                    .Select(static entry => entry.Key)
                    .ToArray();
                if (ungovernedKeys.Length > 0)
                {
                    _logger.LogWarning(
                        "Re-converging the published overlay decision for {SecurityId} after discarding revision {RevisionId} deferred: overlay key(s) {UngovernedKeys} have no governing revision; withdraw them or re-stage them through the governed field-edit route.",
                        request.SecurityId, request.RevisionId, SanitizeForLog(string.Join(",", ungovernedKeys)));
                    return;
                }
            }

            var reviewer = request.Actor;
            if (latestPublished.WorkflowId is Guid workflowId)
            {
                var workflow = await _approvalWorkflow.GetAsync(workflowId, CancellationToken.None).ConfigureAwait(false);
                var workflowReviewer = workflow?.Approvals
                    .Select(static approval => approval.Reviewer)
                    .LastOrDefault(static candidate => !string.IsNullOrWhiteSpace(candidate));
                if (!string.IsNullOrWhiteSpace(workflowReviewer))
                {
                    reviewer = workflowReviewer!;
                }
            }

            await _overrides.RecordApprovalDecisionAsync(
                request.SecurityId,
                new OperatorOverrideDecision(
                    SecurityOverrideApprovalStatusDto.Approved,
                    reviewer,
                    "Published revisions' decision re-converged after discards removed the deferring staged revisions.")
                { RestoresPriorDecision = true },
                CancellationToken.None).ConfigureAwait(false);

            _logger.LogInformation(
                "Discarding revision {RevisionId} for {SecurityId} removed the last staged revision; the published overlay decision was re-converged from revision {PublishedRevisionId}.",
                request.RevisionId, request.SecurityId, latestPublished.RevisionId);
        }, ex => _logger.LogWarning(
                ex,
                "Re-converging the published overlay decision for {SecurityId} failed after discarding revision {RevisionId}; the overlay stays Pending until reconciled.",
                request.SecurityId, request.RevisionId));
}
