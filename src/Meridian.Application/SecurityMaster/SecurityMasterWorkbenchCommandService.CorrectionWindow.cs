using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// ADR-034: a correction bounded by a later terms change is approved and published only with that end
/// date acknowledged. The approval evidence retains the date, and publication compares it again.
/// </summary>
public sealed partial class SecurityMasterWorkbenchCommandService
{
    private readonly ISecurityTermsValidTimeReader? _validTime;

    /// <inheritdoc />
    public async Task<SecurityCorrectionWindowDto> GetCorrectionWindowAsync(Guid securityId, Guid revisionId, CancellationToken ct = default)
    {
        var revision = await GetVisibleRevisionAsync(revisionId, ct).ConfigureAwait(false);
        if (revision is null || revision.SecurityId != securityId)
            throw new SecurityMasterRevisionStateException(revisionId, "does not exist for this security.");
        return await EvaluateCorrectionWindowAsync(revision, ct).ConfigureAwait(false);
    }

    private async Task<SecurityCorrectionWindowDto> EvaluateCorrectionWindowAsync(SecurityMasterRevisionRecord revision, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (_validTime is null || _projectionStore is null || !SecurityCorrectionWindow.Applies(revision)
            || await _projectionStore.GetProjectionAsync(revision.SecurityId, ct).ConfigureAwait(false) is not { } projection)
            return SecurityCorrectionWindow.Unbounded(revision, now);
        var timeline = await _validTime.GetTimelineAsync(revision.SecurityId, ct: ct).ConfigureAwait(false);
        var proposed = new SecurityMasterProposedTermsBuilder(_assetProfileCatalog).Build(projection, revision);
        return SecurityCorrectionWindow.Evaluate(revision, projection, proposed, timeline, now);
    }

    /// <summary>Refuses an unacknowledged end date; otherwise records it in the rationale the gate retains.</summary>
    private async Task<ApproveSecurityMasterRevisionRequest> WithAcknowledgedWindowAsync(
        ApproveSecurityMasterRevisionRequest request, SecurityMasterRevisionRecord revision, CancellationToken ct)
    {
        var window = await EvaluateCorrectionWindowAsync(revision, ct).ConfigureAwait(false);
        if (window.GovernsUntil is not { } until)
            return request;
        if (request.AcknowledgedGovernsUntil != until)
            throw SecurityCorrectionWindow.Refusal(window);
        return request with { Rationale = $"{request.Rationale} {SecurityCorrectionWindow.Marker(until)}" };
    }

    /// <summary>
    /// The end date must be the one the approval recorded. The publisher may acknowledge it instead: a
    /// later change can have moved it since, and approvals from before this rule recorded none.
    /// </summary>
    private async Task EnsurePublicationWindowIsAcknowledgedAsync(
        PublishSecurityMasterRevisionRequest request, SecurityMasterRevisionRecord revision, CancellationToken ct)
    {
        var window = await EvaluateCorrectionWindowAsync(revision, ct).ConfigureAwait(false);
        if (window.GovernsUntil is not { } until || request.AcknowledgedGovernsUntil == until)
            return;
        var workflow = revision.WorkflowId is { } workflowId
            ? await _approvalWorkflow.GetAsync(workflowId, ct).ConfigureAwait(false)
            : null;
        if (workflow?.Approvals.LastOrDefault(static approval => approval.Status == OperationsApprovalStateDto.Approved) is { } approval
            && SecurityCorrectionWindow.IsAcknowledgedIn(approval.Rationale, until))
            return;
        throw SecurityCorrectionWindow.Refusal(window);
    }
}
