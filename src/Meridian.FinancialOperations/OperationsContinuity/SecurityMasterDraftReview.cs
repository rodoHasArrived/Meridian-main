using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.OperationsContinuity;

/// <summary>Immutable accounting coordinates copied from an existing close. No close gates are shared.</summary>
public sealed record SecurityMasterDraftScope(Guid CloseId, Guid FundAccountId, Guid LedgerBookId, string PeriodId)
{
    private const string Prefix = "source-close:";
    public string EvidenceId => $"{Prefix}{CloseId:D}";

    internal static SecurityMasterDraftScope? Retained(OperationsContinuityWorkflow workflow)
        => workflow is
        {
            Purpose: OperationsWorkflowPurposeDto.SecurityMasterRevision, LedgerBookId: { } book,
            SubjectEvidenceId: { } evidence
        }
            && evidence.StartsWith(Prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(evidence[Prefix.Length..], "D", out var closeId)
            ? new(closeId, workflow.FundAccountId, book, workflow.PeriodId) : null;
}

public sealed record SecurityMasterDraftReviewBinding(Guid WorkflowId, long Version);

/// <summary>A draft approval can only use its own workflow. Missing authority fails closed.</summary>
public interface ISecurityMasterDraftReviewService
{
    Task<SecurityMasterDraftReviewBinding?> StartDraftReviewAsync(
        Guid sourceCloseId, long expectedCloseVersion, Guid revisionId, string actor, CancellationToken ct = default)
        => Task.FromResult<SecurityMasterDraftReviewBinding?>(null);

    Task<bool> VerifyDraftReviewAsync(Guid workflowId, Guid revisionId, CancellationToken ct = default)
        => Task.FromResult(false);
}

public sealed partial class OperationsContinuityWorkflowService
{
    public async Task<SecurityMasterDraftReviewBinding?> StartDraftReviewAsync(
        Guid sourceCloseId, long expectedCloseVersion, Guid revisionId, string actor, CancellationToken ct = default)
    {
        if (_revisionWorkflowAuthority is null || revisionId == Guid.Empty || sourceCloseId == Guid.Empty
            || sourceCloseId == revisionId || string.IsNullOrWhiteSpace(actor))
            return null;

        // One workflow per retained revision, including retries between gate submission and binding.
        // A subsequent close transition must not change the scope of an interrupted submission.
        var retained = await _repository.GetAsync(revisionId, ct).ConfigureAwait(false);
        SecurityMasterDraftScope scope;
        if (retained is not null)
        {
            if (SecurityMasterDraftScope.Retained(retained) is not { } saved || saved.CloseId != sourceCloseId)
                return null;
            scope = saved;
        }
        else
        {
            var close = await _repository.GetAsync(sourceCloseId, ct).ConfigureAwait(false);
            if (close is not { Purpose: OperationsWorkflowPurposeDto.Close, LedgerBookId: { } book }
                || close.WorkflowId != sourceCloseId || close.FundAccountId == Guid.Empty || book == Guid.Empty)
                return null;
            if (close.Version != expectedCloseVersion)
                throw new InvalidOperationException("The accounting workflow changed. Refresh it before submitting the revision.");
            scope = new(sourceCloseId, close.FundAccountId, book, close.PeriodId);
        }

        var authority = await _revisionWorkflowAuthority.ResolveDraftAsync(revisionId, scope, actor, ct).ConfigureAwait(false);
        if (authority is null || authority.Maker != actor || authority.EvidenceId != scope.EvidenceId
            || authority.FundAccountId != scope.FundAccountId || authority.LedgerBookId != scope.LedgerBookId
            || authority.PeriodId != scope.PeriodId)
            return null;
        var started = await StartRevisionWorkflowAsync(revisionId, revisionId, actor, authority, ct).ConfigureAwait(false);
        if (!started.Success || started.Workflow is not { } review)
            throw new InvalidOperationException(started.ErrorMessage ?? "The dedicated revision workflow could not start.");
        return new(review.WorkflowId, review.Version);
    }

    public async Task<bool> VerifyDraftReviewAsync(Guid workflowId, Guid revisionId, CancellationToken ct = default)
    {
        if (_revisionWorkflowAuthority is null || workflowId != revisionId || revisionId == Guid.Empty)
            return false;
        var workflow = await _repository.GetAsync(workflowId, ct).ConfigureAwait(false);
        if (workflow is null || SecurityMasterDraftScope.Retained(workflow) is not { } scope)
            return false;
        var authority = await _revisionWorkflowAuthority.ResolveDraftAsync(revisionId, scope, null, ct).ConfigureAwait(false);
        return authority is not null && MatchesAuthority(workflow, authority);
    }
}
