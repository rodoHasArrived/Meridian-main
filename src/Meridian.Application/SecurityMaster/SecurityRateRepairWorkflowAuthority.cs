using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.Ledger;

namespace Meridian.Application.SecurityMaster;

public sealed class SecurityRateRepairWorkflowAuthority(
    ISecurityMasterRevisionStore revisions, ISecurityRateRepairStore? batches,
    ISecurityMasterImpactScopeAccessor scopeAccessor, ILedgerJournalStore ledger,
    IFundProfileTenancyRegistry? ownership = null) : ISecurityMasterRevisionWorkflowAuthority
{
    public async Task<SecurityMasterRevisionWorkflowAuthority?> ResolveAsync(Guid revisionId, string actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actor))
            return null;
        var scope = scopeAccessor.GetRequired();
        var revision = await revisions.GetAsync(revisionId, ct).ConfigureAwait(false);
        if (revision?.ImportMember is { } member)
        {
            if (revisions is not PostgresSecurityMasterRevisionStore durable || actor != revision.DraftedBy
                || revision.State is not (SecurityMasterRevisionStateDto.Draft or SecurityMasterRevisionStateDto.Submitted))
                return null;
            var manifest = await durable.GetImportAsync(member.BatchId, scope, ct).ConfigureAwait(false);
            if (manifest is null)
                return null;
            await manifest.CheckBookAsync(ledger, ct).ConfigureAwait(false);
            return manifest.Authority(revision);
        }
        if (batches is null || revision?.RepairBatchId is not { } batchId || string.IsNullOrWhiteSpace(revision.DraftedBy)
            || !revision.FieldBaseRecorded || revision.FieldPath != "assetSpecificTerms.rateUnit"
            || revision.State is not (SecurityMasterRevisionStateDto.Draft or SecurityMasterRevisionStateDto.Submitted))
            return null;
        var batch = await batches.GetAsync(batchId, scope.TenantId, ct).ConfigureAwait(false);
        if (batch is null || batch.Manifest.CompanyId != scope.CompanyId
            || !batch.Items.Any(item => item.RevisionId == revisionId && item.SecurityId == revision.SecurityId)
            || batch.Manifest.Maker != revision.DraftedBy || batch.Manifest.Request.EvidenceId != revision.RepairEvidenceId
            || batch.Manifest.EvidenceSha256 != revision.RepairEvidenceSha256)
            return null;
        var accounting = batch.Manifest.Request.Scope;
        var book = await ledger.GetLedgerBookAsync(accounting.LedgerBookId, ct).ConfigureAwait(false);
        if (book?.FundProfileId != accounting.FundProfileId || !Guid.TryParse(accounting.PeriodId, out var periodId))
            return null;
        var period = await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
        if (period?.LedgerBookId != accounting.LedgerBookId)
            return null;
        var prepared = batch.Items.Single(item => item.RevisionId == revisionId && item.SecurityId == revision.SecurityId);
        return new(prepared.WorkflowId, revisionId, accounting.FundAccountId, accounting.LedgerBookId, accounting.PeriodId,
            revision.DraftedBy, revision.RepairEvidenceId!, revision.RepairEvidenceSha256!);
    }

    public async Task<SecurityMasterRevisionWorkflowAuthority?> ResolveDraftAsync(
        Guid revisionId, SecurityMasterDraftScope accounting, string? submittingActor, CancellationToken ct = default)
    {
        if (ownership is null || accounting.CloseId == Guid.Empty || accounting.FundAccountId == Guid.Empty
            || accounting.LedgerBookId == Guid.Empty || !Guid.TryParse(accounting.PeriodId, out var periodId))
            return null;
        var revision = await revisions.GetAsync(revisionId, ct).ConfigureAwait(false);
        if (revision is null || revision.ImportMember is not null || revision.RepairBatchId is not null
            || string.IsNullOrWhiteSpace(revision.DraftedBy) || revision.RevisionId != revisionId)
            return null;
        if (submittingActor is not null && (revision.State != SecurityMasterRevisionStateDto.Draft || revision.DraftedBy != submittingActor))
            return null;
        if (submittingActor is null && revision.WorkflowId != revisionId)
            return null;

        var scope = scopeAccessor.GetRequired();
        var book = await ledger.GetLedgerBookAsync(accounting.LedgerBookId, ct).ConfigureAwait(false);
        if (book is null || book.LedgerBookId != accounting.LedgerBookId || string.IsNullOrWhiteSpace(book.FundProfileId)
            || (book.FundStructureNodeKind == FundStructureNodeKindDto.Account && book.FundStructureNodeId != accounting.FundAccountId)
            || (!string.IsNullOrWhiteSpace(revision.FundProfileId)
                && !string.Equals(revision.FundProfileId.Trim(), book.FundProfileId.Trim(), StringComparison.OrdinalIgnoreCase))
            || (await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false))?.LedgerBookId != accounting.LedgerBookId)
            return null;
        // A read must not reserve a previously unowned fund. Match the same scope as impact evidence.
        var owner = await ownership.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false);
        if (owner is null || !SecurityMasterReviewOwnership.Matches(scope, book.FundProfileId, owner))
            return null;

        // Only immutable data participates. The close, reviewer and revision state advance independently.
        var hash = FileSecurityMasterImpactPreviewStore.Hash(new
        {
            Draft = SecurityMasterImpactPreviewService.RevisionFingerprint(revision),
            revision.FieldJustification,
            revision.CandidateDecision,
            accounting.CloseId,
            accounting.FundAccountId,
            accounting.LedgerBookId,
            accounting.PeriodId,
            book.FundProfileId,
            owner.TenantId,
            owner.CompanyId
        });
        return new(revisionId, revisionId, accounting.FundAccountId, accounting.LedgerBookId, accounting.PeriodId,
            revision.DraftedBy, accounting.EvidenceId, hash);
    }
}
