using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

public interface ISecurityMasterRateRepairDraftWriter
{
    Task<SecurityMasterEditResultDto> StageRateRepairAsync(
        UpdateSecurityFieldRequest request, SecurityMasterRevisionDraftContext context, CancellationToken ct = default);
}

public sealed partial class SecurityMasterWorkbenchCommandService : ISecurityMasterRateRepairDraftWriter
{
    public Task<SecurityMasterEditResultDto> StageRateRepairAsync(
        UpdateSecurityFieldRequest request, SecurityMasterRevisionDraftContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.RepairBatchId == Guid.Empty || string.IsNullOrWhiteSpace(context.EvidenceId)
            || !Meridian.Contracts.Integrity.Sha256Digest.IsCanonical(context.EvidenceSha256)
            || request.FieldPath != "assetSpecificTerms.rateUnit")
            throw new ArgumentException("Retained batch, evidence and exact scalar rate-unit field are required.");
        return UpdateSecurityFieldCoreAsync(request, context, ct);
    }

    private readonly IFundProfileTenancyRegistry? _reviewOwnership;

    private async Task<SecurityMasterRevisionRecord?> GetVisibleRevisionAsync(Guid revisionId, CancellationToken ct)
    {
        var revision = await _revisions.GetAsync(revisionId, ct).ConfigureAwait(false);
        if (revision is null)
            return null;
        if (_reviewOwnership is not null && !string.IsNullOrWhiteSpace(revision.FundProfileId)
            && !await SecurityMasterReviewOwnership.AllowsAsync(_reviewOwnership, _impactScope?.GetRequired(),
                revision.FundProfileId, ct).ConfigureAwait(false))
            return null;
        if (revision.ImportMember is not { } member)
        {
            // New individual reviews use the revision id as their workflow id. Revalidate the
            // immutable evidence and current tenant ownership on every bound operation, including
            // discard and publication. Historical completed revisions keep their original binding.
            if (revision is { RepairBatchId: null, WorkflowId: { } bound }
                && (bound == revisionId || revision.State == SecurityMasterRevisionStateDto.Submitted)
                && !await _approvalWorkflow.VerifyDraftReviewAsync(bound, revisionId, ct).ConfigureAwait(false))
                return null;
            return revision;
        }
        if (_impactScope is null || _revisions is not PostgresSecurityMasterRevisionStore durable)
            return null;
        var manifest = await durable.GetImportAsync(member.BatchId, _impactScope.GetRequired(), ct).ConfigureAwait(false);
        if (manifest is null)
            return null;
        manifest.Check(revision);
        return revision;
    }

    private async Task EnsureRevisionWorkflowPurposeAsync(SecurityMasterRevisionRecord revision, Guid workflowId, CancellationToken ct)
    {
        var workflow = await _approvalWorkflow.GetAsync(workflowId, ct).ConfigureAwait(false);
        if (revision.ImportMember is { } import)
        {
            var manifest = _revisions is PostgresSecurityMasterRevisionStore durable && _impactScope is not null
                ? await durable.GetImportAsync(import.BatchId, _impactScope.GetRequired(), ct).ConfigureAwait(false) : null;
            var expected = manifest?.Authority(revision);
            if (expected is null || workflow?.Purpose != OperationsWorkflowPurposeDto.SecurityMasterRevision
                || workflowId != expected.WorkflowId || workflow.WorkflowId != expected.WorkflowId
                || workflow.SubjectRevisionId != expected.RevisionId || workflow.SubjectMaker != expected.Maker
                || workflow.SubjectEvidenceId != expected.EvidenceId || workflow.SubjectEvidenceSha256 != expected.EvidenceSha256
                || workflow.FundAccountId != expected.FundAccountId || workflow.LedgerBookId != expected.LedgerBookId
                || workflow.PeriodId != expected.PeriodId)
                throw new ArgumentException("An imported security requires its own revision workflow, file evidence and accounting scope.");
            return;
        }
        if (revision.RepairBatchId is null)
        {
            if (workflow?.Purpose == OperationsWorkflowPurposeDto.SecurityMasterRevision
                && (workflow.WorkflowId != revision.WorkflowId || workflow.SubjectRevisionId != revision.RevisionId
                    || workflow.SubjectMaker != revision.DraftedBy))
                throw new ArgumentException("The approval workflow does not belong to this draft and maker.");
            return;
        }
        if (workflow is null || workflow.Purpose != OperationsWorkflowPurposeDto.SecurityMasterRevision
            || workflow.SubjectRevisionId != revision.RevisionId || workflow.SubjectMaker != revision.DraftedBy
            || workflow.SubjectEvidenceId != revision.RepairEvidenceId || workflow.SubjectEvidenceSha256 != revision.RepairEvidenceSha256)
            throw new ArgumentException("A repair revision requires its exact subject-scoped workflow, maker and retained evidence; close workflows cannot approve it.");
    }
}
